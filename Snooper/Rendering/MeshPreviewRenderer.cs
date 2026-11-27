using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.GameTypes.Nascar.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.GeometryCollection;
using CUE4Parse.UE4.Assets.Exports.Houdini;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Snooper.Core.Containers;
using Snooper.Core.Containers.Programs;
using Snooper.Core.Containers.Resources;
using Snooper.Core.Containers.Textures;
using Snooper.Hosting;
using Snooper.Rendering.Components.Mesh;
using Snooper.Rendering.Primitives;

namespace Snooper.Rendering;

public sealed class MeshPreviewRenderer : IDisposable
{
    public const int MaxPreviewSize = 128;

    private readonly BlockingCollection<Action<RenderContext>> _jobs = [];
    private unsafe Window* _window;
    private Thread? _worker;
    private volatile bool _isReady;
    public bool IsReady => _isReady;

    public unsafe void Initialize(bool loadBindings)
    {
        if (_isReady)
            return;

        GLFWProvider.EnsureInitialized();
        GLFW.DefaultWindowHints();
        try
        {
            GLFW.WindowHint(WindowHintBool.Visible, false);
            GLFW.WindowHint(WindowHintBool.Focused, false);
            GLFW.WindowHint(WindowHintInt.ContextVersionMajor, 4);
            GLFW.WindowHint(WindowHintInt.ContextVersionMinor, 6);
            GLFW.WindowHint(WindowHintOpenGlProfile.OpenGlProfile, OpenGlProfile.Core);
            _window = GLFW.CreateWindow(MaxPreviewSize, MaxPreviewSize, "Snooper mesh previews", null, null);
        }
        finally
        {
            GLFW.DefaultWindowHints();
        }

        if (_window == null)
            throw new InvalidOperationException("Could not create the mesh preview window.");

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _worker = new Thread(() => Work(ready, loadBindings)) { IsBackground = true, Name = "Snooper mesh previews" };
        _worker.Start();
        try
        {
            ready.Task.GetAwaiter().GetResult();
            _isReady = true;
        }
        catch
        {
            _worker.Join();
            GLFW.DestroyWindow(_window);
            _window = null;
            _worker = null;
            throw;
        }
    }

    private unsafe void Work(TaskCompletionSource ready, bool loadBindings)
    {
        try
        {
            GLFW.MakeContextCurrent(_window);
            if (loadBindings)
                GL.LoadBindings(new GLFWBindingsContext());

            using var context = new RenderContext();
            ready.SetResult();
            foreach (var job in _jobs.GetConsumingEnumerable())
            {
                job(context);
            }
        }
        catch (Exception exception)
        {
            ready.TrySetException(exception);
        }
        finally
        {
            GLFW.MakeContextCurrent(null);
        }
    }

    public Task<byte[]?> RenderAsync(IFileProvider provider, GameFile file, ETexturePlatform texturePlatform)
    {
        if (!_isReady)
            throw new InvalidOperationException("The mesh preview renderer is not initialized.");

        var completion = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Add(context =>
        {
            try
            {
                var package = provider.LoadPackage(file);
                var index = package.GetExportIndex(file.NameWithoutExtension, StringComparison.OrdinalIgnoreCase);
                if (new FPackageIndex(package, Math.Max(0, index) + 1).ResolvedObject?.Object?.Value is not { } asset)
                {
                    completion.SetResult(null);
                    return;
                }

                using var materials = new Materials(texturePlatform);
                completion.SetResult(context.Render(asset, materials));
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });

        return completion.Task;
    }

    public unsafe void Dispose()
    {
        if (!_isReady)
            return;

        _isReady = false;
        _jobs.CompleteAdding();
        _worker?.Join();
        GLFW.DestroyWindow(_window);
        _window = null;
        _jobs.Dispose();
    }

    private sealed class RenderContext : IDisposable
    {
        private const int ShadowSize = MaxPreviewSize / 2;
        private const int MeshPass = 0;
        private const int FloorPass = 1;
        private const int ShadowPass = 2;

        private static readonly Vector3 _eye = Vector3.Normalize(new Vector3(0.62f, 0.43f, 1));
        private static readonly Vector3 _right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, _eye));
        private static readonly Vector3 _up = Vector3.Cross(_eye, _right);

        private readonly EmbeddedShader _shader = new("MeshPreview/preview");
        private readonly VertexArray _vao = new();
        private readonly VertexArray _floorVao = new();
        private readonly VertexArray _sphereVao = new();
        private readonly int _meshBuffer, _indexBuffer;
        private int _sphereBuffer, _sphereIndexBuffer, _sphereIndexCount;
        private readonly int _drawTarget, _readTarget, _drawColor, _drawDepth, _readColor;
        private readonly int _shadowTarget, _shadowTexture;

        public RenderContext()
        {
            _shader.Generate();
            _shader.Link();
            _shader.Use();
            _shader.SetUniform("uEye", _eye);
            _shader.SetUniform("uRight", _right);
            _shader.SetUniform("uUp", _up);
            _shader.SetUniform("uKeyPosition", 1.45f * _eye - 1.6f * _right + 2.2f * _up);
            _shader.SetUniform("uFill", Vector3.Normalize(0.6f * _eye + 0.85f * _right - 0.2f * _up));
            _shader.SetUniform("uRim", Vector3.Normalize(-0.68f * _eye + 0.8f * _right + 0.44f * _up));
            _shader.SetUniform("uViewportSize", (float) MaxPreviewSize);
            _shader.SetUniform("uShadowTexel", 1.5f / ShadowSize);

            _floorVao.Generate();
            _vao.Generate();
            GL.CreateBuffers(1, out _meshBuffer);
            GL.CreateBuffers(1, out _indexBuffer);
            SetVertexLayout(_vao, _meshBuffer, _indexBuffer);

            var samples = Math.Min(4, GL.GetInteger(GetPName.MaxSamples));
            (_drawTarget, _drawColor, _drawDepth) = CreateFramebuffer(samples, true);
            (_readTarget, _readColor, _) = CreateFramebuffer(0, false);
            GL.CreateTextures(TextureTarget.Texture2D, 1, out _shadowTexture);
            GL.TextureStorage2D(_shadowTexture, 1, SizedInternalFormat.R8, ShadowSize, ShadowSize);
            GL.TextureParameter(_shadowTexture, TextureParameterName.TextureMinFilter, (int) TextureMinFilter.Linear);
            GL.TextureParameter(_shadowTexture, TextureParameterName.TextureMagFilter, (int) TextureMagFilter.Linear);
            GL.TextureParameter(_shadowTexture, TextureParameterName.TextureWrapS, (int) TextureWrapMode.ClampToEdge);
            GL.TextureParameter(_shadowTexture, TextureParameterName.TextureWrapT, (int) TextureWrapMode.ClampToEdge);
            GL.CreateFramebuffers(1, out _shadowTarget);
            GL.NamedFramebufferTexture(_shadowTarget, FramebufferAttachment.ColorAttachment0, _shadowTexture, 0);

            if (GL.CheckNamedFramebufferStatus(_shadowTarget, FramebufferTarget.Framebuffer) != FramebufferStatus.FramebufferComplete)
                throw new InvalidOperationException("Could not create the mesh thumbnail shadow framebuffer.");

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _drawTarget);
            GL.Viewport(0, 0, MaxPreviewSize, MaxPreviewSize);
            GL.Enable(EnableCap.DepthTest);
            GL.Enable(EnableCap.Multisample);
        }

        private static (int Target, int Color, int Depth) CreateFramebuffer(int samples, bool depth)
        {
            GL.CreateFramebuffers(1, out int target);
            GL.CreateRenderbuffers(1, out int color);
            GL.NamedRenderbufferStorageMultisample(color, samples, RenderbufferStorage.Rgba8, MaxPreviewSize, MaxPreviewSize);
            GL.NamedFramebufferRenderbuffer(target, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, color);

            var depthBuffer = 0;
            if (depth)
            {
                GL.CreateRenderbuffers(1, out depthBuffer);
                GL.NamedRenderbufferStorageMultisample(depthBuffer, samples, RenderbufferStorage.DepthComponent24, MaxPreviewSize, MaxPreviewSize);
                GL.NamedFramebufferRenderbuffer(target, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, depthBuffer);
            }

            if (GL.CheckNamedFramebufferStatus(target, FramebufferTarget.Framebuffer) != FramebufferStatus.FramebufferComplete)
                throw new InvalidOperationException("Could not create the mesh thumbnail framebuffer.");

            return (target, color, depthBuffer);
        }

        public byte[]? Render(UObject asset, Materials materials)
        {
            if (asset is UMaterialInterface material)
                return RenderMaterial(material, materials);

            var options = materials.Options;
            // Nanite meshes are not supported for preview rendering, this can be changed in the future but Nanite needs to be optimized first
            // Should be noted we still would prefer normal LODs, this only matters for meshes that don't have any normal LODs
            using ObjectDto? mesh = asset switch
            {
                USkinnedAsset { LODModels: { } lods } skinned when lods.Any(lod => !lod.SkipLod) => new SkeletalMeshDto(skinned, options),
                UStaticMesh { RenderData.LODs: { } lods } staticMesh when lods.Any(lod => !lod.SkipLod) => new StaticMeshDto(staticMesh, options),
                UGeometryCollection collection when collection.RenderData?.bHasMeshData != false => new StaticMeshDto(collection, options),
                UHoudiniStaticMesh houdini => new StaticMeshDto(houdini, options),
                UIRMesh { PartsBuffers.Length: > 0 } irMesh => new StaticMeshDto(irMesh, 0, options),
                // UGroomAsset groom => new GroomDto(groom, CancellationToken.None), // TODO: Add when Grooms are supported, they should use hair card LOD for preview by the way (usually second and third LOD)
                _ => null
            };

            return mesh switch
            {
                SkeletalMeshDto skinned => RenderMesh(skinned, materials),
                StaticMeshDto staticMesh => RenderMesh(staticMesh, materials),
                _ => null
            };
        }

        private byte[]? RenderMesh<TVertex>(MeshDto<TVertex> mesh, Materials materials) where TVertex : struct, IMeshVertex
        {
            if (mesh.LODs.FirstOrDefault() is not { IsNanite: false, Vertices.Length: > 0, Indices.Length: >= 3 } lod)
                return null;

            var bounds = lod.CalculateLodBounds();
            var center = bounds.GetCenter();
            var extent = bounds.GetExtent();
            var halfSize = new Vector3(extent.X, extent.Z, extent.Y) * Settings.GlobalScale;
            if (!SetFraming(new Vector3(center.X, center.Z, center.Y) * Settings.GlobalScale, halfSize))
                return null;

            var vertexCount = lod.Vertices.Length;
            var vertices = ArrayPool<Vertex>.Shared.Rent(vertexCount);
            try
            {
                for (var i = 0; i < vertexCount; i++)
                    vertices[i] = Vertex.From(lod.Vertices[i]);

                GL.NamedBufferData(_meshBuffer, vertexCount * Unsafe.SizeOf<Vertex>(), vertices, BufferUsageHint.StreamDraw);
            }
            finally
            {
                ArrayPool<Vertex>.Shared.Return(vertices);
            }

            GL.NamedBufferData(_indexBuffer, lod.Indices.Length * sizeof(uint), lod.Indices, BufferUsageHint.StreamDraw);
            BeginShadowPass(_vao);
            DrawSections(mesh, lod, null);
            BeginMeshPass();
            DrawSections(mesh, lod, materials);
            return ReadPreview();
        }

        private byte[] RenderMaterial(UMaterialInterface material, Materials materials)
        {
            if (_sphereIndexCount == 0)
                CreateMaterialSphere();

            SetFraming(Vector3.Zero, Vector3.One);
            BeginShadowPass(_sphereVao);
            GL.DrawElements(PrimitiveType.Triangles, _sphereIndexCount, DrawElementsType.UnsignedInt, 0);
            BeginMeshPass();
            materials.Bind(_shader, material);
            GL.DrawElements(PrimitiveType.Triangles, _sphereIndexCount, DrawElementsType.UnsignedInt, 0);
            return ReadPreview();
        }

        private void CreateMaterialSphere()
        {
            const int sectors = 32;
            const int stacks = 16;
            const int stride = sectors + 1;
            var sphere = new Sphere(sectors, stacks);
            var positions = sphere.Vertices!;
            var indices = sphere.Indices!;
            var vertices = new Vertex[positions.Length];
            for (var i = 0; i < vertices.Length; i++)
            {
                var position = new Vector3(positions[i].X, positions[i].Z, positions[i].Y);
                var uv = new Vector2((float) (i % stride) / sectors, (float) (i / stride) / stacks);
                vertices[i] = new Vertex(position, new Vector4(position, 1), Vector3.Zero, uv, 0);
            }

            _sphereVao.Generate();
            GL.CreateBuffers(1, out _sphereBuffer);
            GL.CreateBuffers(1, out _sphereIndexBuffer);
            GL.NamedBufferData(_sphereBuffer, vertices.Length * Unsafe.SizeOf<Vertex>(), vertices, BufferUsageHint.StaticDraw);
            GL.NamedBufferData(_sphereIndexBuffer, indices.Length * sizeof(uint), indices, BufferUsageHint.StaticDraw);
            SetVertexLayout(_sphereVao, _sphereBuffer, _sphereIndexBuffer);
            _sphereIndexCount = indices.Length;
        }

        private static void SetVertexLayout(VertexArray vao, int vertexBuffer, int indexBuffer)
        {
            new VertexArrayLayout(vao, (uint) vertexBuffer, Unsafe.SizeOf<Vertex>())
                .Integer(0, 2)
                .Float(1, 4, VertexAttribType.Int2101010Rev, normalized: true, offset: 8)
                .Integer(2, 1, offset: 16);
            GL.VertexArrayElementBuffer(vao, (uint) indexBuffer);
        }

        private bool SetFraming(Vector3 center, Vector3 halfSize)
        {
            var projected = Math.Max(Vector3.Dot(halfSize, Vector3.Abs(_right)), Vector3.Dot(halfSize, Vector3.Abs(_up)));
            if (!float.IsFinite(projected) || projected <= 0)
                return false;

            var halfDepth = Vector3.Dot(halfSize, Vector3.Abs(_eye));
            var inverseDistance = 1 / Math.Max(6 * projected, 5 * halfDepth);
            var min = new Vector2(float.PositiveInfinity);
            var max = new Vector2(float.NegativeInfinity);
            for (var corner = 0; corner < 8; corner++)
            {
                var point = new Vector3(
                    (corner & 1) == 0 ? -halfSize.X : halfSize.X,
                    (corner & 2) == 0 ? -halfSize.Y : halfSize.Y,
                    (corner & 4) == 0 ? -halfSize.Z : halfSize.Z);
                var screen = new Vector2(Vector3.Dot(point, _right), Vector3.Dot(point, _up)) / (1 - Vector3.Dot(point, _eye) * inverseDistance);
                min = Vector2.Min(min, screen);
                max = Vector2.Max(max, screen);
            }

            var size = max - min;
            var scale = 1.8f / Math.Max(size.X, size.Y);
            _shader.SetUniform("uCenter", center);
            _shader.SetUniform("uScale", scale);
            _shader.SetUniform("uFrameOffset", -(min + max) * (0.5f * scale));
            _shader.SetUniform("uInverseDistance", inverseDistance);
            _shader.SetUniform("uDepthScale", 0.9f * (1 - halfDepth * inverseDistance) / Math.Max(halfDepth, 0.0001f));

            _shader.SetUniform("uGroundY", -halfSize.Y - 0.008f * projected);
            return true;
        }

        private void BeginShadowPass(VertexArray vao)
        {
            GL.BindVertexArray(vao);
            GL.BindTextureUnit(2, 0);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowTarget);
            GL.Viewport(0, 0, ShadowSize, ShadowSize);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            _shader.SetUniform("uDrawPass", ShadowPass);
        }

        private void BeginMeshPass()
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _drawTarget);
            GL.Viewport(0, 0, MaxPreviewSize, MaxPreviewSize);
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            DrawFloorShadow();
        }

        private byte[] ReadPreview()
        {
            // Resolve into top down row order for WPF
            GL.BlitNamedFramebuffer(_drawTarget, _readTarget, 0, 0, MaxPreviewSize, MaxPreviewSize, 0, MaxPreviewSize, MaxPreviewSize, 0, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _readTarget);
            var pixels = new byte[MaxPreviewSize * MaxPreviewSize * 4];
            GL.ReadPixels(0, 0, MaxPreviewSize, MaxPreviewSize, PixelFormat.Bgra, PixelType.UnsignedByte, pixels);
            return pixels;
        }

        private void DrawSections<TVertex>(MeshDto<TVertex> mesh, MeshLodDto<TVertex> lod, Materials? materials) where TVertex : struct, IMeshVertex
        {
            foreach (var section in lod.Sections)
            {
                var indexCount = 3L * section.NumFaces;
                if (indexCount <= 0 || section.FirstIndex < 0 || section.FirstIndex + indexCount > lod.Indices.Length)
                    continue;

                materials?.Bind(_shader, mesh.GetMaterial(section)?.Material);
                var indexOffset = (nint) section.FirstIndex * sizeof(uint);
                GL.DrawElements(PrimitiveType.Triangles, (int) indexCount, DrawElementsType.UnsignedInt, indexOffset);
            }
        }

        private void DrawFloorShadow()
        {
            GL.BindTextureUnit(2, _shadowTexture);
            _shader.SetUniform("uDrawPass", FloorPass);
            _floorVao.Bind();
            GL.DepthMask(false);
            GL.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
            GL.DepthMask(true);
            _floorVao.Unbind();
            _shader.SetUniform("uDrawPass", MeshPass);
        }

        public void Dispose()
        {
            _shader.Dispose();
            _vao.Dispose();
            _floorVao.Dispose();
            _sphereVao.Dispose();
            GL.DeleteBuffer(_meshBuffer);
            GL.DeleteBuffer(_indexBuffer);
            GL.DeleteBuffer(_sphereBuffer);
            GL.DeleteBuffer(_sphereIndexBuffer);
            GL.DeleteFramebuffer(_drawTarget);
            GL.DeleteFramebuffer(_readTarget);
            GL.DeleteFramebuffer(_shadowTarget);
            GL.DeleteTexture(_shadowTexture);
            GL.DeleteRenderbuffer(_drawColor);
            GL.DeleteRenderbuffer(_drawDepth);
            GL.DeleteRenderbuffer(_readColor);
        }
    }

    private sealed class Materials(ETexturePlatform texturePlatform) : IDisposable
    {
        public ExportOptions Options { get; } = new(
            naniteMeshFormat: ENaniteMeshFormat.NoNanite,
            texturePlatform: texturePlatform,
            exportMorphTargets: false,
            socketFormat: ESocketFormat.None,
            preferredMeshLodIndex: 1
        );

        private readonly SnooperOptions _textureOptions = new(texturePlatform: texturePlatform, maxTextureMipSize: MaxPreviewSize, singleTextureMip: true);
        private readonly ExportSessionCache _cache = new();
        private readonly Dictionary<string, Texture2D?> _textures = new(StringComparer.OrdinalIgnoreCase);

        public void Bind(ShaderProgram shader, FPackageIndex? reference)
        {
            UMaterialInterface? material = null;
            try
            {
                reference?.TryLoad<UMaterialInterface>(out material);
            }
            catch (Exception e)
            {
                Log.Debug(e, "Could not resolve thumbnail material {Material}", reference?.Name);
            }

            Bind(shader, material);
        }

        public void Bind(ShaderProgram shader, UMaterialInterface? material)
        {
            PbrMaterialDto? surface = null;
            if (material != null)
            {
                try
                {
                    surface = _cache.ResolveMaterial(material, EMaterialDepth.AllLayers);
                }
                catch (Exception e)
                {
                    Log.Debug(e, "Could not resolve thumbnail material {Material}", material.Name);
                }
            }

            var albedo = GetTexture(surface?.BaseColorTexture);
            var masked = surface?.BlendMode == EBlendMode.BLEND_Masked;
            var mask = masked ? GetTexture(surface?.OpacityTexture) : null;
            albedo?.Bind(0);
            mask?.Bind(1);
            shader.SetUniform("uHasAlbedo", albedo != null ? 1 : 0);
            shader.SetUniform("uHasMask", mask != null ? 1 : 0);
            shader.SetUniform("uAlphaCutoff", masked ? surface!.AlphaCutoff : 0);
            shader.SetUniform("uTint", surface is { BaseColor: var tint } ? new Vector3(tint.X, tint.Y, tint.Z) : new Vector3(0.52f, 0.59f, 0.68f));
        }

        private Texture2D? GetTexture(UTexture? asset)
        {
            if (asset is null)
                return null;

            var path = asset.GetPathName();
            if (_textures.TryGetValue(path, out var cached))
                return cached;

            Texture2D? texture = new(asset);
            try
            {
                texture.Prepare(_textureOptions);
                texture.Generate();
                if (!texture.IsReadyForBindless)
                {
                    texture.Dispose();
                    texture = null;
                }
            }
            catch (Exception e)
            {
                texture?.Dispose();
                texture = null;
                Log.Debug(e, "Could not upload thumbnail texture {Path}", path);
            }

            _textures.Add(path, texture);
            return texture;
        }

        public void Dispose()
        {
            foreach (var texture in _textures.Values)
            {
                texture?.Dispose();
            }
        }
    }
}

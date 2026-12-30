using System.Numerics;
using CUE4Parse_Conversion.Dto.Meshes;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Core.Misc;
using ImGuiNET;
using Snooper.Extensions;
using Snooper.Rendering.Components.Transforms;
using Snooper.UI;

namespace Snooper.Rendering.Components.Descriptors;

public readonly struct BoneDescriptor(string name, int parentIndex, FTransform transform)
{
    internal readonly FTransform _transform = transform;

    public readonly string Name = name;
    public readonly int ParentIndex = parentIndex;
    public readonly Matrix4x4 BindPoseLocalMatrix = new Transform(transform).ToMatrix();

    public bool IsRoot => ParentIndex < 0;
}

public class SkeletonDescriptor : IControllable
{
    public string? Name { get; private set; }
    public string? Path { get; private set; }
    public FGuid Guid { get; private set; }

    /// <summary>
    /// this is never modified after construction.
    /// </summary>
    public BoneDescriptor[] BoneDescriptors { get; }

    /// <summary>
    /// model-space transform for each bone for the bind pose
    /// this is never modified after construction.
    /// </summary>
    public Matrix4x4[] BindPoseMatrices { get; }

    public Matrix4x4[] InverseBindPoseMatrices => field ??= [.. BindPoseMatrices.Select(m => Matrix4x4.Invert(m, out var inverse) ? inverse : Matrix4x4.Identity)];

    public IReadOnlyDictionary<string, uint> BoneNameToIndex => _boneNameToIndex;
    private readonly Dictionary<string, uint> _boneNameToIndex;

    public int BoneCount => BoneDescriptors.Length;

    public SkeletonDescriptor(FReferenceSkeleton reference)
    {
        BoneDescriptors = new BoneDescriptor[reference.FinalRefBonePose.Length];
        BindPoseMatrices = new Matrix4x4[BoneCount];
        _boneNameToIndex = new Dictionary<string, uint>(BoneCount, StringComparer.OrdinalIgnoreCase);

        for (var boneIndex = 0u; boneIndex < BoneCount; boneIndex++)
        {
            var info = reference.FinalRefBoneInfo[boneIndex];
            Add(boneIndex, new BoneDescriptor(info.Name.Text, info.ParentIndex, reference.FinalRefBonePose[boneIndex]));
        }
    }

    public SkeletonDescriptor(IReadOnlyList<MeshBoneDto> bones)
    {
        BoneDescriptors = new BoneDescriptor[bones.Count];
        BindPoseMatrices = new Matrix4x4[BoneCount];
        _boneNameToIndex = new Dictionary<string, uint>(BoneCount, StringComparer.OrdinalIgnoreCase);

        for (var boneIndex = 0u; boneIndex < BoneCount; boneIndex++)
        {
            var bone = bones[(int) boneIndex];
            Add(boneIndex, new BoneDescriptor(bone.Name, bone.ParentIndex, bone.Transform));
        }
    }

    private void Add(uint boneIndex, BoneDescriptor descriptor)
    {
        BoneDescriptors[boneIndex] = descriptor;
        BindPoseMatrices[boneIndex] = descriptor.IsRoot ? descriptor.BindPoseLocalMatrix : descriptor.BindPoseLocalMatrix * BindPoseMatrices[descriptor.ParentIndex];
        _boneNameToIndex.Add(descriptor.Name, boneIndex);
    }

    internal void SetOwner(USkeleton owner)
    {
        Name = owner.Name;
        Path = owner.GetCleanPath();
        Guid = owner.Guid;
    }

    public string GetBoneName(int index) => BoneDescriptors[index].Name;
    public int GetBoneParentIndex(int index) => BoneDescriptors[index].ParentIndex;

    private List<int>[]? _boneChildren;
    public IReadOnlyList<int> GetBoneChildren(int index)
    {
        return (_boneChildren ??= Collect())[index];

        List<int>[] Collect()
        {
            var children = new List<int>[BoneCount];
            for (var i = 0; i < children.Length; i++)
            {
                children[i] = [];
            }

            for (var i = 0; i < children.Length; i++)
            {
                var parent = BoneDescriptors[i].ParentIndex;
                if (parent >= 0) children[parent].Add(i);
            }

            return children;
        }
    }

    public void DrawControls()
    {
        var rowH = ImGui.GetTextLineHeightWithSpacing();
        var tblH = 8 * rowH + ImGui.GetFrameHeightWithSpacing();
        var tableW = ImGui.GetContentRegionAvail().X - tblH - ImGui.GetStyle().ItemSpacing.X;
        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.ScrollY;

        if (ImGui.BeginTable("##SkeletonBoneTable", 3, flags, new Vector2(tableW, tblH)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 34f);
            ImGui.TableSetupColumn("Bone", ImGuiTableColumnFlags.WidthStretch, 1.0f);
            ImGui.TableSetupColumn("Parent", ImGuiTableColumnFlags.WidthStretch, 1.0f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < BoneCount; i++)
            {
                var bone = BoneDescriptors[i];
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{i}");

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(bone.Name);

                ImGui.TableNextColumn();
                if (bone.IsRoot) ImGui.TextDisabled("-");
                else ImGui.TextUnformatted($"[{bone.ParentIndex}] {BoneDescriptors[bone.ParentIndex].Name}");
            }
            ImGui.EndTable();
        }

        ImGui.SameLine();
        DrawCanvas(tblH);
    }

    private void DrawCanvas(float size)
    {
        var canvasPos = ImGui.GetCursorScreenPos();
        var canvasSize = new Vector2(size, size);
        ImGui.InvisibleButton("##SkeletonCanvas", canvasSize);
        var isHovered = ImGui.IsItemHovered();
        var mousePos = ImGui.GetMousePos();

        var minX = float.MaxValue; var maxX = float.MinValue;
        var minY = float.MaxValue; var maxY = float.MinValue;
        for (var i = 0; i < BoneCount; i++)
        {
            var m = BindPoseMatrices[i];
            var p = new Vector2(m.M41, -m.M42);

            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var range = MathF.Max(maxX - minX, maxY - minY);
        if (range < 0.0001f) range = 1f;

        const float canvasPad = 24f;
        var fitScale = (MathF.Min(canvasSize.X, canvasSize.Y) - canvasPad * 2f) / range;
        var cx = (minX + maxX) * 0.5f;
        var cy = (minY + maxY) * 0.5f;

        Vector2 ToScreen(int bone) => new(canvasPos.X + canvasSize.X * 0.5f + (BindPoseMatrices[bone].M41 - cx) * fitScale, canvasPos.Y + canvasSize.Y * 0.5f + (-BindPoseMatrices[bone].M42 - cy) * fitScale);

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(canvasPos, canvasPos + canvasSize, 0xFF_14_14_14);
        dl.AddRect(canvasPos, canvasPos + canvasSize, 0xFF_32_32_32);

        // bone connections
        for (var i = 0; i < BoneCount; i++)
        {
            var pi = BoneDescriptors[i].ParentIndex;
            if (pi < 0) continue;
            dl.AddLine(ToScreen(pi), ToScreen(i), 0xFF_50_50_50, 1f);
        }

        // joints + hover detection
        var hoveredBone = -1;
        var bestDist    = 9f;
        for (var i = 0; i < BoneCount; i++)
        {
            var sp = ToScreen(i);
            var isRoot = BoneDescriptors[i].IsRoot;
            dl.AddCircleFilled(sp, isRoot ? 4.5f : 2.5f, isRoot ? 0xFF_00_AA_FF : 0xFF_80_C0_FF);

            if (isHovered)
            {
                var d = Vector2.Distance(mousePos, sp);
                if (d < bestDist)
                {
                    bestDist = d;
                    hoveredBone = i;
                }
            }
        }

        if (hoveredBone >= 0)
        {
            var sp = ToScreen(hoveredBone);
            var bone = BoneDescriptors[hoveredBone];
            dl.AddCircle(sp, 6f, 0xFF_00_FF_CC, 0, 1.5f);

            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"[{hoveredBone}] {bone.Name}");
            if (!bone.IsRoot)
            {
                ImGui.TextUnformatted($"Parent: [{bone.ParentIndex}] {BoneDescriptors[bone.ParentIndex].Name}");
            }
            ImGui.EndTooltip();
        }
    }
}

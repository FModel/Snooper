layout(binding = 0) uniform sampler2D uAlbedo;
layout(binding = 1) uniform sampler2D uMask;
layout(binding = 2) uniform sampler2D uGroundShadow;

uniform bool uHasAlbedo;
uniform bool uHasMask;
uniform int uDrawPass;
uniform float uAlphaCutoff;
uniform float uViewportSize;
uniform float uShadowTexel;
uniform vec3 uTint;
uniform vec3 uEye;
uniform vec3 uKeyPosition;
uniform vec3 uFill;
uniform vec3 uRim;

const int FLOOR_PASS = 1;
const int SHADOW_PASS = 2;

in vec3 vNormal;
in vec3 vPosition;
in vec2 vUv;
layout(location = 0) out vec4 oColor;

vec4 shadeFloor()
{
    vec2 toEdge = min(gl_FragCoord.xy, vec2(uViewportSize) - gl_FragCoord.xy);
    float feather = smoothstep(5.0, 14.0, min(toEdge.x, toEdge.y));
    vec2 diagonal = vec2(uShadowTexel);
    vec2 otherDiagonal = vec2(uShadowTexel, -uShadowTexel);
    float coverage = 0.4 * texture(uGroundShadow, vUv).r + 0.15 * (texture(uGroundShadow, vUv + diagonal).r + texture(uGroundShadow, vUv - diagonal).r + texture(uGroundShadow, vUv + otherDiagonal).r + texture(uGroundShadow, vUv - otherDiagonal).r);
    float alpha = 0.30 * coverage * feather;

    return vec4(vec3(0.035, 0.043, 0.059) * alpha, alpha);
}

vec4 shadeMesh()
{
    vec4 albedo = uHasAlbedo ? texture(uAlbedo, vUv) : vec4(1.0);
    float opacity = uHasMask ? texture(uMask, vUv).r : albedo.a;
    if (opacity < uAlphaCutoff) discard;

    vec3 normal = dot(vNormal, vNormal) > 0.001 ? normalize(vNormal) : vec3(0.0, 1.0, 0.0);
    if (dot(normal, uEye) < 0.0) normal = -normal;

    vec3 toKey = uKeyPosition - vPosition;
    float distanceSquared = dot(toKey, toKey);
    vec3 key = toKey * inversesqrt(distanceSquared);
    float keyStrength = 9.0 / (distanceSquared + 2.0);
    float diffuse = smoothstep(-0.1, 1.0, dot(normal, key));
    float fillAmount = max(dot(normal, uFill), 0.0);
    float facing = max(dot(normal, uEye), 0.0);
    float rim = smoothstep(0.15, 0.95, 1.0 - facing) * max(dot(normal, uRim), 0.0);
    vec3 light = vec3(0.19) + diffuse * keyStrength * vec3(1.48, 1.25, 1.03) + fillAmount * vec3(0.14, 0.22, 0.38);

    // Keep the backlight visible on dark materials and away from front facing surfaces
    vec3 color = albedo.rgb * uTint * light + rim * vec3(0.14, 0.27, 0.49);
    vec3 mapped = color / (vec3(1.0) + 0.28 * color);
    return vec4(pow(clamp(mapped, 0.0, 1.0), vec3(1.0 / 2.2)), 1.0);
}

void main()
{
    switch (uDrawPass)
    {
        case SHADOW_PASS:
            oColor = vec4(1.0);
            break;
        case FLOOR_PASS:
            oColor = shadeFloor();
            break;
        default:
            oColor = shadeMesh();
            break;
    }
}

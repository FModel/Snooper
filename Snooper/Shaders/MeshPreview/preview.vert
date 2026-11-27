layout(location = 0) in uvec2 aPosition;
layout(location = 1) in vec4 aNormal;
layout(location = 2) in uint aUv;

uniform vec3 uCenter;
uniform vec3 uEye;
uniform vec3 uRight;
uniform vec3 uUp;
uniform vec2 uFrameOffset;
uniform float uScale;
uniform float uDepthScale;
uniform float uInverseDistance;
uniform float uGroundY;
uniform int uDrawPass;

const int FLOOR_PASS = 1;
const int SHADOW_PASS = 2;

out vec3 vNormal;
out vec3 vPosition;
out vec2 vUv;

void main()
{
    if (uDrawPass == FLOOR_PASS)
    {
        vUv = vec2(gl_VertexID & 1, gl_VertexID >> 1);
        gl_Position = vec4(vUv * 2.0 - 1.0, 0.0, 1.0);
        return;
    }

    vec3 position = vec3(unpackHalf2x16(aPosition.x), unpackHalf2x16(aPosition.y).x) - uCenter;
    bool shadowPass = uDrawPass == SHADOW_PASS;
    if (shadowPass)
    {
        position.xz += max(position.y - uGroundY, 0.0) * vec2(0.3, -0.18);
        position.y = uGroundY;
    }

    float depth = dot(position, uEye);
    float clipW = 1.0 - depth * uInverseDistance;
    vec2 screen = vec2(dot(position, uRight), dot(position, uUp)) * uScale + uFrameOffset * clipW;
    gl_Position = vec4(screen, shadowPass ? 0.0 : -depth * uDepthScale, clipW);
    if (shadowPass) return;

    vNormal = aNormal.xyz;
    vPosition = position * uScale;
    vUv = unpackHalf2x16(aUv);
}

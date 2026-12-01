const camera = `
uniform vec2 u_camera;
uniform vec2 u_viewport;
uniform float u_scale;
uniform highp usampler2D u_layerVisible;
bool visible(uint id) {
  return texelFetch(u_layerVisible, ivec2(int(id & 255u), int(id >> 8)), 0).r != 0u;
}
vec4 clip(vec2 pixel) { return vec4(pixel * 2.0 / u_viewport, 0.0, 1.0); }
`;

export const lineVertex = `#version 300 es
precision highp float;
precision highp int;
layout(location=0) in vec2 a_corner;
layout(location=1) in vec4 a_points;
layout(location=2) in vec4 a_color;
layout(location=3) in uint a_flags;
uniform float u_pixelRatio;
${camera}
out vec2 v_local;
flat out vec4 v_color;
flat out float v_length;
flat out float v_radius;
flat out uint v_style;
void main() {
  if (!visible(a_flags & 65535u)) {
    gl_Position = vec4(2.0, 2.0, 0.0, 1.0);
    return;
  }
  vec2 delta = (a_points.zw - a_points.xy) * u_scale;
  float len = length(delta);
  vec2 tangent = len > 0.00001 ? delta / len : vec2(1.0, 0.0);
  vec2 perpendicular = vec2(-tangent.y, tangent.x);
  float radius = float((a_flags >> 16u) & 255u) * u_pixelRatio * 0.05;
  float padding = radius + 1.5;
  float along = mix(-padding, len + padding, a_corner.x);
  float across = a_corner.y * padding;
  vec2 start = (a_points.xy - u_camera) * u_scale;
  gl_Position = clip(start + tangent * along + perpendicular * across);
  v_local = vec2(along, across);
  v_length = len;
  v_radius = radius;
  v_color = a_color;
  v_style = a_flags >> 24u;
}`;

export const lineFragment = `#version 300 es
precision highp float;
precision highp int;
uniform float u_pixelRatio;
in vec2 v_local;
flat in vec4 v_color;
flat in float v_length;
flat in float v_radius;
flat in uint v_style;
out vec4 color;
void main() {
  float endDistance = v_local.x - clamp(v_local.x, 0.0, v_length);
  float distance = length(vec2(endDistance, v_local.y)) - v_radius;
  if (v_style > 0u && v_length > 3.0 * u_pixelRatio) {
    float x = clamp(v_local.x, 0.0, v_length) / u_pixelRatio;
    if (v_style == 1u) {
      distance = max(distance, (abs(mod(x + 4.0, 13.0) - 6.5) - 4.0) * u_pixelRatio);
    } else if (v_style == 2u) {
      float m = mod(x, 18.0);
      float dash = abs(m - 4.0) - 4.0;
      float dotDistance = length(vec2((m - 13.0) * u_pixelRatio, v_local.y)) - v_radius;
      distance = max(distance, min(dash * u_pixelRatio, dotDistance));
    } else {
      float m = mod(x + 3.0, 6.0) - 3.0;
      distance = max(distance, length(vec2(m * u_pixelRatio, v_local.y)) - v_radius);
    }
  }
  float coverage = 1.0 - smoothstep(-0.65, 0.65, distance);
  color = vec4(v_color.rgb, v_color.a * coverage);
}`;

export const triangleVertex = `#version 300 es
precision highp float;
precision highp int;
layout(location=0) in vec2 a_point;
layout(location=1) in vec4 a_color;
layout(location=2) in uint a_layer;
${camera}
out vec4 v_color;
void main() {
  gl_Position = visible(a_layer) ? clip((a_point - u_camera) * u_scale) : vec4(2.0, 2.0, 0.0, 1.0);
  v_color = a_color;
}`;

export const triangleFragment = `#version 300 es
precision mediump float;
in vec4 v_color;
out vec4 color;
void main() { color = v_color; }
`;

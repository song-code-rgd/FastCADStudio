import { type FcadModel } from './fcadLoader';
import { lineVertex, lineFragment, triangleVertex, triangleFragment } from './shaders';

interface Program {
  handle: WebGLProgram;
  camera: WebGLUniformLocation | null;
  viewport: WebGLUniformLocation | null;
  scale: WebGLUniformLocation | null;
  ratio: WebGLUniformLocation | null;
}
const QUAD = new Float32Array([0, -1, 1, -1, 1, 1, 0, -1, 1, 1, 0, 1]);

export class GlDrawing {
  private readonly lines: Program;
  private readonly triangles: Program;
  private readonly lineVao: WebGLVertexArrayObject;
  private readonly triangleVao: WebGLVertexArrayObject;
  private readonly lineBuffer: WebGLBuffer;
  private readonly triangleBuffer: WebGLBuffer;
  private readonly texture: WebGLTexture;
  private readonly layerPixel = new Uint8Array(1);

  constructor(private readonly gl: WebGL2RenderingContext, visible: Uint8Array) {
    this.lines = this.createProgram(lineVertex, lineFragment);
    this.triangles = this.createProgram(triangleVertex, triangleFragment);
    this.lineVao = this.allocate(gl.createVertexArray());
    this.triangleVao = this.allocate(gl.createVertexArray());
    this.lineBuffer = this.allocate(gl.createBuffer());
    this.triangleBuffer = this.allocate(gl.createBuffer());

    gl.bindVertexArray(this.lineVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.allocate(gl.createBuffer()));
    gl.bufferData(gl.ARRAY_BUFFER, QUAD, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 8, 0);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.lineBuffer);
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1, 4, gl.FLOAT, false, 24, 0);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribPointer(2, 4, gl.UNSIGNED_BYTE, true, 24, 16);
    gl.enableVertexAttribArray(3);
    gl.vertexAttribIPointer(3, 1, gl.UNSIGNED_INT, 24, 20);
    gl.vertexAttribDivisor(1, 1);
    gl.vertexAttribDivisor(2, 1);
    gl.vertexAttribDivisor(3, 1);

    gl.bindVertexArray(this.triangleVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.triangleBuffer);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 16, 0);
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1, 4, gl.UNSIGNED_BYTE, true, 16, 8);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribIPointer(2, 1, gl.UNSIGNED_INT, 16, 12);
    gl.bindVertexArray(null);

    this.texture = this.allocate(gl.createTexture());
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8UI, 256, 256, 0, gl.RED_INTEGER, gl.UNSIGNED_BYTE, visible);
    gl.enable(gl.BLEND);
    gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    gl.clearColor(0, 0, 0, 0);
  }

  upload(model: FcadModel | undefined, visible: Uint8Array): void {
    const gl = this.gl;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.lineBuffer);
    if (model) gl.bufferData(gl.ARRAY_BUFFER, model.lineBytes, gl.STATIC_DRAW);
    else gl.bufferData(gl.ARRAY_BUFFER, 0, gl.STATIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.triangleBuffer);
    if (model) {
      gl.bufferData(gl.ARRAY_BUFFER, model.triangleBytes, gl.STATIC_DRAW);
      model.triangleBytes = new Uint8Array(0);
    } else {
      gl.bufferData(gl.ARRAY_BUFFER, 0, gl.STATIC_DRAW);
    }
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, 256, 256, gl.RED_INTEGER, gl.UNSIGNED_BYTE, visible);
  }

  setVisible(id: number, visible: number): void {
    const gl = this.gl;
    this.layerPixel[0] = visible;
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    gl.texSubImage2D(gl.TEXTURE_2D, 0, id & 255, id >>> 8, 1, 1, gl.RED_INTEGER, gl.UNSIGNED_BYTE, this.layerPixel);
  }

  render(model: FcadModel, x: number, y: number, zoom: number, width: number, height: number, ratio: number): void {
    const gl = this.gl;
    gl.viewport(0, 0, width, height);
    gl.clear(gl.COLOR_BUFFER_BIT);
    if (model.triVertexCount) {
      this.use(this.triangles, x, y, zoom, width, height, ratio);
      gl.bindVertexArray(this.triangleVao);
      gl.drawArrays(gl.TRIANGLES, 0, model.triVertexCount);
    }
    if (model.lineCount) {
      this.use(this.lines, x, y, zoom, width, height, ratio);
      gl.bindVertexArray(this.lineVao);
      gl.drawArraysInstanced(gl.TRIANGLES, 0, 6, model.lineCount);
    }
  }

  private use(p: Program, x: number, y: number, zoom: number, width: number, height: number, ratio: number): void {
    const gl = this.gl;
    gl.useProgram(p.handle);
    gl.uniform2f(p.camera, x, y);
    gl.uniform2f(p.viewport, width, height);
    gl.uniform1f(p.scale, zoom * ratio);
    gl.uniform1f(p.ratio, ratio);
  }

  private allocate<T>(resource: T | null): T {
    if (resource === null) throw new Error('WebGL2 无法分配渲染器资源。');
    return resource;
  }

  private createProgram(vertex: string, fragment: string): Program {
    const gl = this.gl;
    const compile = (type: number, text: string) => {
      const shader = this.allocate(gl.createShader(type));
      gl.shaderSource(shader, text);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader) ?? '着色器编译失败。');
      return shader;
    };
    const vert = compile(gl.VERTEX_SHADER, vertex), frag = compile(gl.FRAGMENT_SHADER, fragment);
    const handle = this.allocate(gl.createProgram());
    gl.attachShader(handle, vert);
    gl.attachShader(handle, frag);
    gl.linkProgram(handle);
    gl.deleteShader(vert);
    gl.deleteShader(frag);
    if (!gl.getProgramParameter(handle, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(handle) ?? '着色器链接失败。');
    gl.useProgram(handle);
    gl.uniform1i(gl.getUniformLocation(handle, 'u_layerVisible'), 0);
    return {
      handle, camera: gl.getUniformLocation(handle, 'u_camera'),
      viewport: gl.getUniformLocation(handle, 'u_viewport'), scale: gl.getUniformLocation(handle, 'u_scale'),
      ratio: gl.getUniformLocation(handle, 'u_pixelRatio')
    };
  }
}

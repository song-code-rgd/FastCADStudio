import { type FcadModel } from './fcadLoader';
import { blitFragment, blitVertex, lineFragment, lineVertex, triangleFragment, triangleVertex } from './shaders';

interface Program {
  handle: WebGLProgram;
  camera: WebGLUniformLocation | null;
  viewport: WebGLUniformLocation | null;
  scale: WebGLUniformLocation | null;
  ratio: WebGLUniformLocation | null;
  minLenSq: WebGLUniformLocation | null;
}

interface BlitProgram {
  handle: WebGLProgram;
  tex: WebGLUniformLocation | null;
  camera: WebGLUniformLocation | null;
  viewport: WebGLUniformLocation | null;
  scale: WebGLUniformLocation | null;
  fboCamera: WebGLUniformLocation | null;
  fboViewport: WebGLUniformLocation | null;
  fboScale: WebGLUniformLocation | null;
}

const QUAD = new Float32Array([0, -1, 1, -1, 1, 1, 0, -1, 1, 1, 0, 1]);
export const MEGA_THRESHOLD = 350_000;
const CHUNK_SIZE = 350_000;

export class GlDrawing {
  private readonly lines: Program;
  private readonly triangles: Program;
  private readonly blit: BlitProgram;
  private readonly lineVao: WebGLVertexArrayObject;
  private readonly triangleVao: WebGLVertexArrayObject;
  private readonly blitVao: WebGLVertexArrayObject;
  private readonly lineBuffer: WebGLBuffer;
  private readonly triangleBuffer: WebGLBuffer;
  private readonly texture: WebGLTexture;
  private readonly layerPixel = new Uint8Array(1);
  private boundLineOffset = -1;

  private fbo: WebGLFramebuffer | null = null;
  private fboTex: WebGLTexture | null = null;
  private fboWidth = 0;
  private fboHeight = 0;
  private fboCamX = 0;
  private fboCamY = 0;
  private fboScale = 1;
  private fboValid = false;

  private refineOffset = 0;
  private refineTotal = 0;

  constructor(private readonly gl: WebGL2RenderingContext, visible: Uint8Array) {
    this.lines = this.createProgram(lineVertex, lineFragment);
    this.triangles = this.createProgram(triangleVertex, triangleFragment);
    this.blit = this.createBlitProgram();
    this.lineVao = this.allocate(gl.createVertexArray());
    this.triangleVao = this.allocate(gl.createVertexArray());
    this.blitVao = this.allocate(gl.createVertexArray());
    this.lineBuffer = this.allocate(gl.createBuffer());
    this.triangleBuffer = this.allocate(gl.createBuffer());

    gl.bindVertexArray(this.lineVao);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.allocate(gl.createBuffer()));
    gl.bufferData(gl.ARRAY_BUFFER, QUAD, gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 8, 0);
    gl.enableVertexAttribArray(1);
    gl.enableVertexAttribArray(2);
    gl.enableVertexAttribArray(3);
    gl.vertexAttribDivisor(1, 1);
    gl.vertexAttribDivisor(2, 1);
    gl.vertexAttribDivisor(3, 1);
    this.bindLineInstanceOffset(0);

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
    this.cancelRefining();
    this.fboValid = false;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.lineBuffer);
    if (model) gl.bufferData(gl.ARRAY_BUFFER, model.lineBytes, gl.STATIC_DRAW);
    else gl.bufferData(gl.ARRAY_BUFFER, 0, gl.STATIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.triangleBuffer);
    if (model) {
      gl.bufferData(gl.ARRAY_BUFFER, model.triangleBytes, gl.STATIC_DRAW);
      model.triangleBytes = new Uint8Array(0);
    } else {
      gl.bufferData(gl.ARRAY_BUFFER, 0, gl.STATIC_DRAW);
      this.releaseFbo();
    }
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, 256, 256, gl.RED_INTEGER, gl.UNSIGNED_BYTE, visible);
  }

  setVisible(id: number, visible: number): void {
    const gl = this.gl;
    this.layerPixel[0] = visible;
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.texture);
    gl.texSubImage2D(gl.TEXTURE_2D, 0, id & 255, id >>> 8, 1, 1, gl.RED_INTEGER, gl.UNSIGNED_BYTE, this.layerPixel);
  }

  render(model: FcadModel, x: number, y: number, zoom: number, width: number, height: number, ratio: number, minLenSq = 0): void {
    const gl = this.gl;
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, width, height);
    gl.clear(gl.COLOR_BUFFER_BIT);
    if (model.triVertexCount) {
      this.use(this.triangles, x, y, zoom, width, height, ratio, 0);
      gl.bindVertexArray(this.triangleVao);
      gl.drawArrays(gl.TRIANGLES, 0, model.triVertexCount);
    }
    if (model.lineCount) {
      this.use(this.lines, x, y, zoom, width, height, ratio, minLenSq);
      gl.bindVertexArray(this.lineVao);
      this.bindLineInstanceOffset(0);
      gl.drawArraysInstanced(gl.TRIANGLES, 0, 6, model.lineCount);
    }
  }

  canSnapshot(): boolean {
    return this.fboValid && this.fboWidth > 0 && this.fboHeight > 0;
  }

  isRefining(): boolean {
    return this.refineOffset < this.refineTotal;
  }

  refineProgress(): number {
    return this.refineTotal > 0 ? Math.min(1, this.refineOffset / this.refineTotal) : 1;
  }

  cancelRefining(): void {
    this.refineOffset = 0;
    this.refineTotal = 0;
  }

  beginProgressive(model: FcadModel, x: number, y: number, zoom: number, width: number, height: number, ratio: number): number {
    const gl = this.gl;
    this.ensureFbo(width, height);
    this.fboCamX = x;
    this.fboCamY = y;
    this.fboScale = zoom * ratio;
    this.fboValid = false;
    this.refineOffset = 0;
    this.refineTotal = model.lineCount;

    gl.bindFramebuffer(gl.FRAMEBUFFER, this.fbo);
    gl.viewport(0, 0, width, height);
    gl.clear(gl.COLOR_BUFFER_BIT);

    let calls = 0;
    if (model.triVertexCount) {
      this.use(this.triangles, x, y, zoom, width, height, ratio, 0);
      gl.bindVertexArray(this.triangleVao);
      gl.drawArrays(gl.TRIANGLES, 0, model.triVertexCount);
      calls++;
    }
    calls += this.stepProgressive(x, y, zoom, width, height, ratio);
    return calls;
  }

  stepProgressive(x: number, y: number, zoom: number, width: number, height: number, ratio: number): number {
    const gl = this.gl;
    let calls = 0;
    if (this.fbo && this.refineOffset < this.refineTotal) {
      const count = Math.min(CHUNK_SIZE, this.refineTotal - this.refineOffset);
      gl.bindFramebuffer(gl.FRAMEBUFFER, this.fbo);
      gl.viewport(0, 0, this.fboWidth, this.fboHeight);
      this.use(this.lines, this.fboCamX, this.fboCamY, this.fboScale / ratio, this.fboWidth, this.fboHeight, ratio, 0.25);
      gl.bindVertexArray(this.lineVao);
      this.bindLineInstanceOffset(this.refineOffset * 24);
      gl.drawArraysInstanced(gl.TRIANGLES, 0, 6, count);
      this.refineOffset += count;
      calls++;
    }
    this.fboValid = true;
    this.blitSnapshot(x, y, zoom, width, height, ratio);
    return calls;
  }

  blitSnapshot(x: number, y: number, zoom: number, width: number, height: number, ratio: number): void {
    if (!this.fboTex || !this.fboValid) return;
    const gl = this.gl;
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, width, height);
    gl.clear(gl.COLOR_BUFFER_BIT);

    gl.useProgram(this.blit.handle);
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, this.fboTex);
    gl.uniform1i(this.blit.tex, 1);
    gl.uniform2f(this.blit.camera, x, y);
    gl.uniform2f(this.blit.viewport, width, height);
    gl.uniform1f(this.blit.scale, zoom * ratio);
    gl.uniform2f(this.blit.fboCamera, this.fboCamX, this.fboCamY);
    gl.uniform2f(this.blit.fboViewport, this.fboWidth, this.fboHeight);
    gl.uniform1f(this.blit.fboScale, this.fboScale);

    gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    gl.bindVertexArray(this.blitVao);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
    gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  }

  private bindLineInstanceOffset(offsetBytes: number): void {
    if (this.boundLineOffset === offsetBytes) return;
    const gl = this.gl;
    gl.bindBuffer(gl.ARRAY_BUFFER, this.lineBuffer);
    gl.vertexAttribPointer(1, 4, gl.FLOAT, false, 24, offsetBytes);
    gl.vertexAttribPointer(2, 4, gl.UNSIGNED_BYTE, true, 24, offsetBytes + 16);
    gl.vertexAttribIPointer(3, 1, gl.UNSIGNED_INT, 24, offsetBytes + 20);
    this.boundLineOffset = offsetBytes;
  }

  private ensureFbo(width: number, height: number): void {
    if (this.fbo && this.fboTex && this.fboWidth === width && this.fboHeight === height) return;
    this.releaseFbo();
    const gl = this.gl;
    const tex = this.allocate(gl.createTexture());
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA8, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);

    const fbo = this.allocate(gl.createFramebuffer());
    gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);

    this.fbo = fbo;
    this.fboTex = tex;
    this.fboWidth = width;
    this.fboHeight = height;
    this.fboValid = false;
  }

  private releaseFbo(): void {
    const gl = this.gl;
    if (this.fbo) gl.deleteFramebuffer(this.fbo);
    if (this.fboTex) gl.deleteTexture(this.fboTex);
    this.fbo = null;
    this.fboTex = null;
    this.fboWidth = 0;
    this.fboHeight = 0;
    this.fboValid = false;
  }

  private use(p: Program, x: number, y: number, zoom: number, width: number, height: number, ratio: number, minLenSq: number): void {
    const gl = this.gl;
    gl.useProgram(p.handle);
    gl.uniform2f(p.camera, x, y);
    gl.uniform2f(p.viewport, width, height);
    gl.uniform1f(p.scale, zoom * ratio);
    gl.uniform1f(p.ratio, ratio);
    if (p.minLenSq !== null) gl.uniform1f(p.minLenSq, minLenSq);
  }

  private allocate<T>(resource: T | null): T {
    if (resource === null) throw new Error('WebGL2 无法分配渲染器资源。');
    return resource;
  }

  private compileShader(type: number, text: string): WebGLShader {
    const gl = this.gl;
    const shader = this.allocate(gl.createShader(type));
    gl.shaderSource(shader, text);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader) ?? '着色器编译失败。');
    return shader;
  }

  private linkProgram(vertex: string, fragment: string): WebGLProgram {
    const gl = this.gl;
    const vert = this.compileShader(gl.VERTEX_SHADER, vertex);
    const frag = this.compileShader(gl.FRAGMENT_SHADER, fragment);
    const handle = this.allocate(gl.createProgram());
    gl.attachShader(handle, vert);
    gl.attachShader(handle, frag);
    gl.linkProgram(handle);
    gl.deleteShader(vert);
    gl.deleteShader(frag);
    if (!gl.getProgramParameter(handle, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(handle) ?? '着色器链接失败。');
    return handle;
  }

  private createProgram(vertex: string, fragment: string): Program {
    const gl = this.gl;
    const handle = this.linkProgram(vertex, fragment);
    gl.useProgram(handle);
    gl.uniform1i(gl.getUniformLocation(handle, 'u_layerVisible'), 0);
    return {
      handle,
      camera: gl.getUniformLocation(handle, 'u_camera'),
      viewport: gl.getUniformLocation(handle, 'u_viewport'),
      scale: gl.getUniformLocation(handle, 'u_scale'),
      ratio: gl.getUniformLocation(handle, 'u_pixelRatio'),
      minLenSq: gl.getUniformLocation(handle, 'u_minLenSq')
    };
  }

  private createBlitProgram(): BlitProgram {
    const gl = this.gl;
    const handle = this.linkProgram(blitVertex, blitFragment);
    return {
      handle,
      tex: gl.getUniformLocation(handle, 'u_fboTex'),
      camera: gl.getUniformLocation(handle, 'u_camera'),
      viewport: gl.getUniformLocation(handle, 'u_viewport'),
      scale: gl.getUniformLocation(handle, 'u_scale'),
      fboCamera: gl.getUniformLocation(handle, 'u_fboCamera'),
      fboViewport: gl.getUniformLocation(handle, 'u_fboViewport'),
      fboScale: gl.getUniformLocation(handle, 'u_fboScale')
    };
  }
}

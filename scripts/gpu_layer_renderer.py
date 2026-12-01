#!/usr/bin/env python3
"""moderngl + glfw backend for the three-layer viewer in ``layer_viewer.py``.

The CPU path affine-resamples one 7504x3612 RGBA layer per visible layer on
every edit (~13 s/frame).  This module instead uploads each layer once as an
RGBA texture and draws all visible layers with one shader program and one
full-window quad, so a frame is three draw calls whatever the canvas size.

Screen geometry mirrors the PIL path exactly.  The canvas is the widest scaled
layer plus a ``32`` px margin on every side, each layer sits at
``(MARGIN + dx, MARGIN + dy)`` and is scaled by its own factor.  The canvas is
mapped into the window with ``view_scale = min(w / CW, h / CH)`` and centred.
``draw`` also takes an optional ``view=(cx, cy, zoom)``: that canvas point sits
at the framebuffer centre with the scale multiplied by ``zoom`` (``None`` is
the fitted, centred view), which doubles as the viewer's 8x virtual zoom.
The fragment shader converts ``gl_FragCoord`` (window pixels, y up) to canvas
pixels (y down), then to layer pixels (integer coordinates are pixel centres,
matching ``PIL.Image.transform``), discards anything outside the texture and
samples with a straight-alpha ``over`` blend on a ``#202020`` clear colour.

``GpuRenderer(width, height)`` opens a visible window for interactive use;
``GpuRenderer.offscreen(width, height)`` creates a standalone context plus a
framebuffer object, so ``--selftest`` and ``--render-frame`` need no window.
"""
from __future__ import annotations

from array import array
from dataclasses import dataclass
from typing import Any

import glfw
import moderngl
from PIL import Image

CLEAR_COLOUR = (32 / 255, 32 / 255, 32 / 255, 1.0)
TEXTURE_CACHE_LIMIT = 8
QUAD = (
    -1.0, -1.0, 1.0, -1.0, -1.0, 1.0,
    -1.0, 1.0, 1.0, -1.0, 1.0, 1.0,
)

VERTEX_SHADER = """#version 330 core
in vec2 in_vert;

void main() {
    gl_Position = vec4(in_vert, 0.0, 1.0);
}
"""

# ``u_view`` is the canvas top-left corner in framebuffer pixels: x is the left
# edge and y is the top edge measured upwards from the bottom of the window.
# ``gl_FragCoord`` is the centre of the fragment, so ``canvas`` is that centre
# and ``p`` lands on a texture pixel centre when a layer is unscaled.
FRAGMENT_SHADER = """#version 330 core
uniform sampler2D u_tex;
uniform vec2 u_view;
uniform float u_view_scale;
uniform vec2 u_layer_pos;
uniform float u_layer_scale;
uniform vec2 u_tex_size;
uniform float u_alpha;

out vec4 frag;

void main() {
    vec2 canvas = vec2((gl_FragCoord.x - u_view.x) / u_view_scale,
                       (u_view.y - gl_FragCoord.y) / u_view_scale);
    vec2 p = (canvas - 0.5 - u_layer_pos) / u_layer_scale + 0.5;
    if (p.x < 0.0 || p.y < 0.0 || p.x >= u_tex_size.x || p.y >= u_tex_size.y) {
        discard;
    }
    vec4 texel = texture(u_tex, p / u_tex_size);
    frag = vec4(texel.rgb, texel.a * u_alpha);
}
"""


@dataclass
class LayerDraw:
    """One texture placed on the canvas: top-left position, scale and alpha."""

    texture: moderngl.Texture
    pos: tuple[float, float]
    scale: float = 1.0
    alpha: float = 1.0


def view_origin(width: int, height: int, canvas_w: int, canvas_h: int,
                cx: float, cy: float,
                zoom: float) -> tuple[float, float, float]:
    """Return ``(left, top, scale)`` mapping canvas pixels to framebuffer ones.

    ``scale`` is the fit scale ``min(width / canvas_w, height / canvas_h)``
    times ``zoom``, ``(cx, cy)`` is the canvas point pinned to the framebuffer
    centre and ``top`` is the canvas top edge measured upwards from the bottom
    of the framebuffer (GL's direction).  ``zoom == 1.0`` is the fit view, so
    the anchor cannot move it: the whole canvas stays centred.
    """
    base = min(width / canvas_w, height / canvas_h)
    scale = base * zoom
    if zoom == 1.0:
        cx, cy = canvas_w / 2.0, canvas_h / 2.0
    left = width / 2.0 - cx * scale
    top = height / 2.0 + cy * scale
    return left, top, scale


def _create_window(width: int, height: int, title: str) -> Any:
    """Open a visible 3.3 core window and make its context current."""
    if not glfw.init():
        raise RuntimeError("glfw.init() failed")
    glfw.window_hint(glfw.CONTEXT_VERSION_MAJOR, 3)
    glfw.window_hint(glfw.CONTEXT_VERSION_MINOR, 3)
    glfw.window_hint(glfw.OPENGL_PROFILE, glfw.OPENGL_CORE_PROFILE)
    glfw.window_hint(glfw.OPENGL_FORWARD_COMPAT, glfw.TRUE)
    window = glfw.create_window(width, height, title, None, None)
    if window is None:
        glfw.terminate()
        raise RuntimeError("glfw.create_window() failed")
    glfw.make_context_current(window)
    return window


class GpuRenderer:
    """One GL context, one program, one quad, one texture per uploaded layer."""

    def __init__(self, width: int, height: int, *,
                 title: str = "layer viewer",
                 texture_filter: int = moderngl.LINEAR,
                 cache_limit: int = TEXTURE_CACHE_LIMIT) -> None:
        """Open a visible window of ``width`` x ``height`` for interactive use."""
        window = _create_window(width, height, title)
        context = moderngl.create_context(require=330)
        self._setup(context, context.screen, window, width, height,
                    texture_filter, cache_limit)
        self._glfw = True

    @classmethod
    def offscreen(cls, width: int, height: int, *,
                  texture_filter: int = moderngl.LINEAR,
                  cache_limit: int = TEXTURE_CACHE_LIMIT) -> GpuRenderer:
        """Create a windowless renderer drawing into a ``width`` x ``height`` FBO."""
        context = moderngl.create_standalone_context(require=330)
        framebuffer = context.simple_framebuffer((width, height), components=4)
        renderer = cls.__new__(cls)
        renderer._setup(context, framebuffer, None, width, height,
                        texture_filter, cache_limit)
        renderer._glfw = False
        return renderer

    def _setup(self, context: moderngl.Context, framebuffer: Any,
               window: Any, width: int, height: int, texture_filter: int,
               cache_limit: int) -> None:
        """Store the context and build the program, quad and blend state."""
        self.ctx = context
        self.fbo = framebuffer
        self.window = window
        self.width = width
        self.height = height
        self.texture_filter = texture_filter
        self.cache_limit = cache_limit
        self.canvas: tuple[int, int] | None = None
        self.textures: dict[object, moderngl.Texture] = {}
        if window is not None:
            self.width, self.height = glfw.get_framebuffer_size(window)
        self.program = context.program(vertex_shader=VERTEX_SHADER,
                                       fragment_shader=FRAGMENT_SHADER)
        self.program["u_tex"] = 0
        self.quad = context.buffer(array("f", QUAD).tobytes())
        self.vao = context.vertex_array(
            self.program, [(self.quad, "2f", "in_vert")])
        context.enable(moderngl.BLEND)
        # Separate alpha: RGB blends like PIL's alpha_composite, while the
        # alpha channel keeps an opaque canvas (a = a + 1 * (1 - a) == 1).
        context.blend_func = (moderngl.SRC_ALPHA, moderngl.ONE_MINUS_SRC_ALPHA,
                              moderngl.ONE, moderngl.ONE_MINUS_SRC_ALPHA)

    def resize(self, width: int | None = None,
               height: int | None = None) -> None:
        """Refresh the framebuffer size after a window resize."""
        if self.window is None:
            return
        if width is None or height is None:
            width, height = glfw.get_framebuffer_size(self.window)
        if width > 0 and height > 0:
            self.width, self.height = width, height

    def upload(self, key: object, image: Image.Image,
               texture_filter: int | None = None) -> moderngl.Texture:
        """Upload ``image`` once per ``key`` and return its cached texture."""
        texture = self.textures.get(key)
        if texture is not None:
            return texture
        rgba = image.convert("RGBA")
        texture = self.ctx.texture(rgba.size, 4, rgba.tobytes())
        texture.build_mipmaps()
        chosen = self.texture_filter if texture_filter is None else texture_filter
        texture.filter = (chosen, chosen)
        texture.repeat_x = False
        texture.repeat_y = False
        self.textures[key] = texture
        while len(self.textures) > self.cache_limit:
            oldest = next(iter(self.textures))
            self.release(oldest)
        return texture

    def release(self, key: object) -> None:
        """Drop one cached texture (used when a character leaves the cache)."""
        texture = self.textures.pop(key, None)
        if texture is not None:
            texture.release()

    def set_canvas(self, width: int, height: int) -> None:
        """Remember the canvas size used when ``draw`` gets no explicit canvas."""
        self.canvas = (width, height)

    def draw(self, layers: list[LayerDraw], clear: bool = True,
             canvas: tuple[int, int] | None = None,
             view: tuple[float, float, float] | None = None) -> None:
        """Draw ``layers`` bottom-to-top and present the result.

        ``view`` is ``(centre_x, centre_y, zoom)`` in canvas pixels: that point
        stays pinned to the framebuffer centre and the fit scale is multiplied
        by ``zoom``.  ``None`` (the default) is the fitted, centred view.
        """
        if canvas is None:
            canvas = self.canvas or (self.width, self.height)
        canvas_w, canvas_h = canvas
        cx, cy, zoom = view or (canvas_w / 2.0, canvas_h / 2.0, 1.0)
        left, top, view_scale = view_origin(self.width, self.height,
                                            canvas_w, canvas_h, cx, cy, zoom)
        self.fbo.use()
        self.ctx.viewport = (0, 0, self.width, self.height)
        if clear:
            self.ctx.clear(*CLEAR_COLOUR)
        self.program["u_view"].value = (left, top)
        self.program["u_view_scale"].value = view_scale
        self.ctx.enable(moderngl.BLEND)
        for layer in layers:
            layer.texture.use(location=0)
            self.program["u_layer_pos"].value = layer.pos
            self.program["u_layer_scale"].value = layer.scale
            self.program["u_tex_size"].value = layer.texture.size
            self.program["u_alpha"].value = layer.alpha
            self.vao.render(moderngl.TRIANGLES, vertices=6)
        if self.window is not None:
            glfw.swap_buffers(self.window)

    def finish(self) -> None:
        """Block until every queued draw call has completed (for timings)."""
        self.ctx.finish()

    def read(self) -> Image.Image:
        """Return the framebuffer as a top-down ``RGBA`` image."""
        width, height = self.fbo.size
        data = self.fbo.read(components=4, alignment=1)
        image = Image.frombytes("RGBA", (width, height), data)
        return image.transpose(Image.Transpose.FLIP_TOP_BOTTOM)

    def close(self) -> None:
        """Release every GL object and destroy the window."""
        for key in list(self.textures):
            self.release(key)
        self.vao.release()
        self.quad.release()
        self.program.release()
        if self.fbo is not self.ctx.screen:
            self.fbo.release()
        self.ctx.release()
        if self.window is not None:
            glfw.destroy_window(self.window)
            self.window = None
        if self._glfw:
            glfw.terminate()
            self._glfw = False

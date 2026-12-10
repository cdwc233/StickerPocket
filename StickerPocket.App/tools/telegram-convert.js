/*
 * StickerPocket · Telegram 动画贴纸转 GIF
 *
 * 两种输入：
 *   webm —— Telegram 视频贴纸（VP9 + alpha）；
 *   tgs  —— Telegram 动画贴纸（gzip 压缩的 Lottie JSON），用 lottie-web 渲染到 canvas。
 *
 * WebM 有两条路径：
 *   fast —— WebCodecs(telegram-webm.js)：整条流解码（60 帧约 14ms），alpha 侧流单独解出后合成；
 *   seek —— <video> 逐帧 seek（每帧约 9.5ms），VideoDecoder 不可用或异常时回退。
 * 实测同一份软边透明样本：fast 189ms / seek 495ms，且两条路径的 alpha 逐像素一致。
 *
 * 两种输入最终都交给 gifenc 编码，透明处理与抖音导入保持一致
 * （rgba4444 + 一位 alpha + dispose=2）。帧率压到 15fps，单次最多 90 帧。
 */
(function () {
  'use strict';

  var MAX_FRAMES = 90;
  var TARGET_FPS = 15;

  // 单帧 512² 的 median-cut 量化约 7ms，是编码环节最重的 CPU 步骤。
  // 每 5 帧重建一次调色板，在色彩还原与耗时之间取平衡（重建次数从 30 次降到 6 次）。
  var PALETTE_INTERVAL = 5;

  /** GIF 只有全透明/不透明两态：alpha 二值化，并把透明像素 RGB 归零。 */
  function normalizeAlpha(rgba) {
    var hasTransparent = false;
    for (var index = 3; index < rgba.length; index += 4) {
      if (rgba[index] < 128) {
        hasTransparent = true;
        rgba[index - 3] = 0;
        rgba[index - 2] = 0;
        rgba[index - 1] = 0;
        rgba[index] = 0;
      } else {
        rgba[index] = 255;
      }
    }
    return hasTransparent;
  }

  /**
   * GIF 写出器：接受已排布好的 RGBA，负责调色板复用、透明索引与帧写出。
   * 逐帧 seek 与 WebCodecs 两条路径共用这一层，保证产物一致。
   */
  function createGifWriter(width, height, gifenc) {
    var encoder = gifenc.GIFEncoder();
    var palette = null;
    var paletteIndex = -PALETTE_INTERVAL;
    var transparentIndex = -1;
    var hasAlpha = false;

    function buildPalette(rgba, frameIndex) {
      palette = gifenc.quantize(rgba, 255, { format: 'rgba4444', oneBitAlpha: true });
      paletteIndex = frameIndex;
      transparentIndex = -1;
      if (!hasAlpha) return;

      for (var entry = 0; entry < palette.length; entry++) {
        if (palette[entry].length >= 4 && palette[entry][3] === 0) {
          transparentIndex = entry;
          break;
        }
      }

      if (transparentIndex < 0) {
        palette.push([0, 0, 0, 0]);
        transparentIndex = palette.length - 1;
      }
    }

    return {
      push: function (rgba, delay, frameIndex, isFirst) {
        var transparent = normalizeAlpha(rgba);
        if (isFirst) hasAlpha = transparent;

        var index = frameIndex || 0;
        if (palette === null || index - paletteIndex >= PALETTE_INTERVAL) {
          buildPalette(rgba, index);
        }

        var indexed = gifenc.applyPalette(rgba, palette, 'rgba4444');
        var options = { palette: palette, delay: delay };
        if (transparentIndex >= 0) {
          options.transparent = true;
          options.transparentIndex = transparentIndex;
          options.dispose = 2;
        }

        encoder.writeFrame(indexed, width, height, options);
      },
      finish: function () {
        encoder.finish();
        return encoder.bytes();
      }
    };
  }

  /** 画布源：把 video / lottie canvas 画进内部画布后取出 RGBA。 */
  function createCanvasEncoder(width, height, gifenc) {
    var canvas = document.createElement('canvas');
    canvas.width = Math.max(1, width || 512);
    canvas.height = Math.max(1, height || 512);
    var context = canvas.getContext('2d', { willReadFrequently: true });
    var writer = createGifWriter(canvas.width, canvas.height, gifenc);

    return {
      push: function (source, delay, frameWidth, frameHeight, isFirst, frameIndex) {
        if (frameWidth && frameWidth !== canvas.width) canvas.width = frameWidth;
        if (frameHeight && frameHeight !== canvas.height) canvas.height = frameHeight;

        context.clearRect(0, 0, canvas.width, canvas.height);
        context.drawImage(source, 0, 0, canvas.width, canvas.height);

        writer.push(
          context.getImageData(0, 0, canvas.width, canvas.height).data,
          delay,
          frameIndex,
          isFirst);
      },
      finish: writer.finish
    };
  }

  /** 先挂监听再改 currentTime，避免 seeked 事件早于监听丢失。 */
  function seekTo(video, time) {
    return new Promise(function (resolve) {
      if (Math.abs(video.currentTime - time) < 0.0005) {
        resolve();
        return;
      }

      var timer = 0;
      var finish = function () {
        video.removeEventListener('seeked', finish);
        if (timer) clearTimeout(timer);
        resolve();
      };
      timer = setTimeout(finish, 3000);
      video.addEventListener('seeked', finish);
      video.currentTime = Math.max(0, time);
    });
  }

  async function decodeDuration(video) {
    if (isFinite(video.duration) && video.duration > 0) return video.duration;

    // 部分 WebM 没有索引，先跳到很远的位置让内核算总时长。
    video.currentTime = 1e6;
    await new Promise(function (resolve) {
      var finish = function () {
        video.removeEventListener('durationchange', finish);
        resolve();
      };
      video.addEventListener('durationchange', finish);
      setTimeout(finish, 2000);
    });
    return isFinite(video.duration) && video.duration > 0 ? video.duration : 2;
  }

  /** 回退路径：<video> 逐帧 seek。 */
  async function webmToGifSeek(bytes, gifenc) {
    var url = URL.createObjectURL(new Blob([bytes], { type: 'video/webm' }));
    var video = document.createElement('video');
    video.muted = true;
    video.playsInline = true;
    video.preload = 'auto';
    video.src = url;

    try {
      await new Promise(function (resolve, reject) {
        video.onloadeddata = function () { resolve(); };
        video.onerror = function () { reject(new Error('WebM 无法解码')); };
        setTimeout(function () { reject(new Error('WebM 解码超时')); }, 20000);
      });

      var width = video.videoWidth;
      var height = video.videoHeight;
      if (!width || !height) throw new Error('WebM 尺寸无效');

      var duration = await decodeDuration(video);
      var frames = Math.max(1, Math.min(MAX_FRAMES, Math.round(duration * TARGET_FPS)));
      var delay = Math.round(1000 / TARGET_FPS);
      var encoder = createCanvasEncoder(width, height, gifenc);

      for (var index = 0; index < frames; index++) {
        await seekTo(video, Math.min(duration * 0.999, index / TARGET_FPS));
        encoder.push(video, delay, width, height, index === 0, index);
      }

      return { bytes: encoder.finish(), frames: frames, width: width, height: height, path: 'seek' };
    } finally {
      video.removeAttribute('src');
      video.load();
      URL.revokeObjectURL(url);
    }
  }

  /** 取与目标时间最接近的帧下标（时间戳单调递增，游标只向前推进）。 */
  function nearestIndex(frames, cursor, targetMs) {
    while (cursor + 1 < frames.length) {
      var current = Math.abs(frames[cursor].timestamp / 1000 - targetMs);
      var next = Math.abs(frames[cursor + 1].timestamp / 1000 - targetMs);
      if (next > current) break;
      cursor++;
    }

    return cursor;
  }

  /** 主路径：WebCodecs 整条流解码 + alpha 侧流合成。 */
  async function webmToGifFast(bytes, gifenc, webm) {
    var info = webm.parse(bytes);
    if (info.blocks.length === 0) throw new Error('未解析到视频块');
    if (info.blocks.length > webm.maxFrames) {
      throw new Error('帧数超出直解上限（' + info.blocks.length + '）');
    }

    var config = await webm.chooseConfig(info.width, info.height);
    if (!config) throw new Error('没有可用的 VP9 解码配置');

    var width = info.width;
    var height = info.height;
    var mainFrames = await webm.decodeFrames(bytes, info, config, false);
    if (mainFrames.length === 0) throw new Error('解码无输出');

    var alphaFrames = info.alphaBlocks > 0
      ? await webm.decodeFrames(bytes, info, config, true)
      : [];

    try {
      var sourceFps = info.defaultDurationNs > 0 ? 1e9 / info.defaultDurationNs : 30;
      var durationSec = mainFrames.length / sourceFps;
      var count = Math.max(1, Math.min(MAX_FRAMES, Math.round(durationSec * TARGET_FPS)));
      var delay = Math.round(1000 / TARGET_FPS);
      var writer = createGifWriter(width, height, gifenc);

      var mainCursor = 0;
      var alphaCursor = 0;
      for (var index = 0; index < count; index++) {
        var targetMs = index * (1000 / TARGET_FPS);
        mainCursor = nearestIndex(mainFrames, mainCursor, targetMs);

        var rgba = await webm.frameToRgba(mainFrames[mainCursor], width, height);
        if (alphaFrames.length > 0) {
          alphaCursor = nearestIndex(alphaFrames, alphaCursor, targetMs);
          var mask = await webm.frameToMask(alphaFrames[alphaCursor], width, height);
          for (var pixel = 0; pixel < width * height; pixel++) {
            rgba[pixel * 4 + 3] = mask[pixel];
          }
        }

        writer.push(rgba, delay, index, index === 0);
      }

      return {
        bytes: writer.finish(),
        frames: count,
        width: width,
        height: height,
        path: 'webcodecs'
      };
    } finally {
      for (var closed = 0; closed < mainFrames.length; closed++) {
        try { mainFrames[closed].close(); } catch (ignored) { }
      }
      for (var alphaClosed = 0; alphaClosed < alphaFrames.length; alphaClosed++) {
        try { alphaFrames[alphaClosed].close(); } catch (ignored) { }
      }
    }
  }

  async function gunzip(bytes) {
    if (typeof DecompressionStream === 'undefined') {
      throw new Error('当前内核不支持 gzip 解压');
    }

    var stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('gzip'));
    return new Uint8Array(await new Response(stream).arrayBuffer());
  }

  async function tgsToGif(bytes, gifenc, lottie) {
    if (!lottie) throw new Error('Lottie 渲染器未就绪');

    var json = new TextDecoder('utf-8').decode(await gunzip(bytes));
    var animationData;
    try {
      animationData = JSON.parse(json);
    } catch (error) {
      throw new Error('TGS 内容不是合法的 Lottie JSON');
    }

    var holder = document.createElement('div');
    holder.style.cssText = 'position:fixed;left:-10000px;top:0;width:512px;height:512px;';
    document.body.appendChild(holder);

    var animation = lottie.loadAnimation({
      container: holder,
      renderer: 'canvas',
      loop: false,
      autoplay: false,
      animationData: animationData,
      rendererSettings: { clearCanvas: true }
    });

    try {
      await new Promise(function (resolve, reject) {
        if (animation.isLoaded) {
          resolve();
          return;
        }

        animation.addEventListener('DOMLoaded', resolve);
        setTimeout(function () { reject(new Error('Lottie 渲染超时')); }, 20000);
      });

      var canvas = holder.querySelector('canvas');
      if (!canvas || !canvas.width || !canvas.height) throw new Error('Lottie 未生成画布');

      var sourceFps = animationData.fr > 0 ? animationData.fr : 30;
      var fps = Math.max(1, Math.min(TARGET_FPS, sourceFps));
      var total = Math.max(1, Math.min(MAX_FRAMES, Math.round(animation.totalFrames)));
      var delay = Math.round(1000 / fps);

      // Lottie 的画布尺寸会被设备像素比放大（150% 缩放时 512 → 768），
      // 统一收敛到 Telegram 贴纸标准的 512×512，避免输出体积随显示器 DPI 变化。
      var size = 512;
      var encoder = createCanvasEncoder(size, size, gifenc);

      for (var index = 0; index < total; index++) {
        animation.goToAndStop(index, true);
        encoder.push(canvas, delay, size, size, index === 0, index);
      }

      return {
        bytes: encoder.finish(),
        frames: total,
        width: size,
        height: size,
        path: 'lottie'
      };
    } finally {
      animation.destroy();
      holder.remove();
    }
  }

  async function webmToGif(bytes, gifenc, webm) {
    // VideoDecoder 只在安全上下文暴露：页面由 https 虚拟主机加载时才会进入 fast 路径。
    if (webm && typeof VideoDecoder !== 'undefined') {
      try {
        return await webmToGifFast(bytes, gifenc, webm);
      } catch (error) {
        // 失败即回退：宁可慢一点，也不能因为解码器差异丢图。
        if (typeof console !== 'undefined' && console.warn) {
          console.warn('[StickerPocket] WebCodecs 转码失败，回退逐帧 seek：' + error.message);
        }
      }
    }

    return await webmToGifSeek(bytes, gifenc);
  }

  async function convert(kind, bytes, dependencies) {
    var deps = dependencies || {};
    var gifenc = deps.gifenc || window.gifenc;
    if (!gifenc) throw new Error('GIF 编码器未就绪');

    if (kind === 'webm') {
      return await webmToGif(bytes, gifenc, deps.webm || window.TelegramWebm);
    }

    if (kind === 'tgs') {
      return await tgsToGif(bytes, gifenc, deps.lottie || window.lottie);
    }

    throw new Error('不支持的贴纸类型：' + kind);
  }

  window.TelegramConvert = { convert: convert, maxFrames: MAX_FRAMES, fps: TARGET_FPS };
})();

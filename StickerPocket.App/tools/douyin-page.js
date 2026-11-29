/*
 * StickerPocket · 抖音收藏表情页面侧脚本
 * 由宿主以 ExecuteScriptAsync 注入到 www.douyin.com 页面上下文执行。
 *
 * 设计要点：
 *   1. 请求走页面同源 fetch / XHR，由抖音自身的前端 SDK 完成 a_bogus 签名，
 *      宿主无需内置签名算法，也不需要导出 Cookie。
 *   2. 动图转 GIF 复用页面内 WebCodecs(ImageDecoder) + gifenc，
 *      与主流油猴脚本的实现保持一致，宿主不引入额外原生依赖。
 *   3. 图片字节通过虚构域名 https://memesync.example 交换，避免 base64 大字符串；
 *      该域名的请求由宿主 WebResourceRequested 拦截并补 CORS 头（不能用虚拟主机映射，
 *      映射域名下的请求不会触发该事件）。
 *   依赖：window.gifenc（宿主注入 gifenc.js 后可用）
 */
(function () {
  'use strict';

  if (window.__memesyncDouyin) return;

  var LIST_API = '/aweme/v1/web/im/resource/list/aggregation';
  var FILES_ORIGIN = 'https://memesync.example';
  var BASE_PARAMS = {
    device_platform: 'webapp',
    aid: '1128',
    channel: 'channel_pc_web',
    scenes: 'CUSTOM_STICKER_PAGE',
    version_code: '170400',
    version_name: '17.4.0',
    cookie_enabled: 'true',
    screen_width: String(window.screen ? window.screen.width : 1536),
    screen_height: String(window.screen ? window.screen.height : 864),
    browser_language: 'zh-CN',
    browser_platform: 'Win32',
    browser_name: 'Chrome',
    browser_version: '131.0.0.0',
    browser_online: 'true',
    engine_name: 'Blink',
    engine_version: '131.0.0.0',
    os_name: 'Windows',
    os_version: '10',
    cpu_core_num: String(navigator.hardwareConcurrency || 8),
    device_memory: '8',
    platform: 'PC'
  };

  function post(message) {
    try {
      if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(message);
    } catch (error) {
      /* 宿主未就绪时忽略 */
    }
  }

  function stableId(url) {
    var matched = String(url || '').match(/\/([A-Za-z0-9~_-]{16,})~tplv/);
    if (matched) return matched[1];
    var clean = String(url || '').split('?')[0];
    return clean.substring(clean.lastIndexOf('/') + 1) || clean;
  }

  function pickUrl(info) {
    if (!info || !info.url_list || !info.url_list.length) return '';
    var best = info.url_list[0];
    for (var index = 0; index < info.url_list.length; index++) {
      if (/origin/i.test(info.url_list[index])) return info.url_list[index];
    }
    return best;
  }

  function isAnimatedUrl(url) {
    return /\.awebp(\?|$)/i.test(String(url || '').split('?')[0]);
  }

  function buildUrl(cursor, size) {
    var pairs = [];
    for (var key in BASE_PARAMS) {
      if (!Object.prototype.hasOwnProperty.call(BASE_PARAMS, key)) continue;
      pairs.push(encodeURIComponent(key) + '=' + encodeURIComponent(BASE_PARAMS[key]));
    }
    pairs.push('custom_cursor=' + encodeURIComponent(String(cursor)));
    pairs.push('custom_page_size=' + encodeURIComponent(String(size)));
    return LIST_API + '?' + pairs.join('&');
  }

  function xhrGet(url) {
    return new Promise(function (resolve, reject) {
      var xhr = new XMLHttpRequest();
      xhr.open('GET', url, true);
      xhr.withCredentials = true;
      xhr.timeout = 20000;
      xhr.onload = function () { resolve({ status: xhr.status, text: xhr.responseText || '' }); };
      xhr.onerror = function () { reject(new Error('网络请求失败')); };
      xhr.ontimeout = function () { reject(new Error('网络请求超时')); };
      xhr.send();
    });
  }

  /**
   * 拉取一页数据。优先 fetch（多数情况下会被页面 SDK 挂钩并自动签名），
   * 失败或 403 时退回 XHR（部分版本的挂钩只覆盖 XHR）。
   */
  async function requestPage(cursor, size) {
    var url = buildUrl(cursor, size);
    var lastError = null;

    try {
      var response = await fetch(url, { credentials: 'include', headers: { accept: 'application/json, text/plain, */*' } });
      if (response.ok) {
        var text = await response.text();
        return parsePayload(text);
      }
      lastError = new Error('接口返回 HTTP ' + response.status);
    } catch (error) {
      lastError = error;
    }

    try {
      var raw = await xhrGet(url);
      if (raw.status >= 200 && raw.status < 300) return parsePayload(raw.text);
      lastError = new Error('接口返回 HTTP ' + raw.status);
    } catch (error) {
      lastError = error;
    }

    throw lastError || new Error('接口请求失败');
  }

  function parsePayload(text) {
    var data;
    try {
      data = JSON.parse(text);
    } catch (error) {
      throw new Error('接口返回内容无法解析（可能被风控拦截）');
    }
    if (!data || typeof data !== 'object') throw new Error('接口返回内容为空');
    if (!data.custom_sticker_page_list) {
      var detail = data.status_msg || data.message || '';
      throw new Error(detail ? '接口未返回表情数据：' + detail : '接口未返回表情数据，请在页面确认已登录');
    }
    return data;
  }

  async function fetchAll(onProgress) {
    var collected = new Map();
    var cursor = 0;
    var page = 0;
    var guard = 0;

    while (guard++ < 60) {
      var data = await requestPage(cursor, 100);
      var list = data.custom_sticker_page_list || {};
      var resources = list.resources || [];

      for (var r = 0; r < resources.length; r++) {
        var stickers = resources[r] && resources[r].stickers ? resources[r].stickers : [];
        for (var s = 0; s < stickers.length; s++) {
          var sticker = stickers[s] || {};
          var animatedInfo = sticker.animate_url;
          var staticInfo = sticker.static_url;
          var url = pickUrl(animatedInfo) || pickUrl(staticInfo);
          if (!url) continue;

          var animated = !!pickUrl(animatedInfo) || isAnimatedUrl(url);
          var id = String(sticker.id_str || sticker.id || stableId(url));
          if (!id || collected.has(id)) continue;

          collected.set(id, {
            id: id,
            url: url,
            animated: animated,
            width: Number(sticker.width || 0) || 0,
            height: Number(sticker.height || 0) || 0
          });
        }
      }

      page++;
      if (onProgress) onProgress(collected.size, page);

      var hasMore = !!list.has_more;
      var next = Number(list.next_cursor || 0);
      if (!hasMore || !next || next === cursor) break;
      cursor = next;
    }

    return Array.from(collected.values());
  }

  /* ------------------------------------------------------------------ */
  /* 转码                                                                */
  /* ------------------------------------------------------------------ */

  function sniffFormat(bytes) {
    if (bytes.length < 12) return 'unknown';
    if (bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x46 &&
        bytes[8] === 0x57 && bytes[9] === 0x45 && bytes[10] === 0x42 && bytes[11] === 0x50) return 'webp';
    if (bytes[0] === 0x47 && bytes[1] === 0x49 && bytes[2] === 0x46) return 'gif';
    if (bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47) return 'png';
    if (bytes[0] === 0xff && bytes[1] === 0xd8) return 'jpg';
    return 'unknown';
  }

  function mimeOf(format) {
    if (format === 'webp') return 'image/webp';
    if (format === 'gif') return 'image/gif';
    if (format === 'png') return 'image/png';
    if (format === 'jpg') return 'image/jpeg';
    return 'application/octet-stream';
  }

  /** 读取 WebP 的 ANMF 分块，取出每帧真实延时（毫秒） */
  function parseWebpDurations(bytes) {
    var out = [];
    if (sniffFormat(bytes) !== 'webp') return out;
    var view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    var pos = 12;
    while (pos + 8 <= bytes.length) {
      var fourcc = String.fromCharCode(bytes[pos], bytes[pos + 1], bytes[pos + 2], bytes[pos + 3]);
      var size = view.getUint32(pos + 4, true);
      if (fourcc === 'ANMF' && size >= 16) {
        var base = pos + 8;
        out.push(bytes[base + 12] | (bytes[base + 13] << 8) | (bytes[base + 14] << 16));
      }
      pos += 8 + size + (size & 1);
    }
    return out;
  }

  async function stillToPng(bytes, mime) {
    var bitmap = await createImageBitmap(new Blob([bytes], { type: mime }));
    var canvas = document.createElement('canvas');
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    canvas.getContext('2d').drawImage(bitmap, 0, 0);
    if (bitmap.close) bitmap.close();
    return await new Promise(function (resolve) {
      canvas.toBlob(function (blob) { resolve(blob); }, 'image/png');
    });
  }

  /**
   * GIF 只有全透明/不透明两态：把 alpha 二值化，并把透明像素的 RGB 归零。
   * 归零是必须的 —— 否则透明像素会带着原始颜色参与最近色匹配，
   * 与调色板里的透明项 [0,0,0,0] 出现"距离平局"，进而被判成实心色（表现就是黑底或残色）。
   */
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

  async function animatedToGif(bytes, mime) {
    if (typeof ImageDecoder === 'undefined') throw new Error('当前浏览器内核不支持动图解码');
    if (!window.gifenc) throw new Error('GIF 编码器未就绪');

    var decoder = new ImageDecoder({ data: bytes, type: mime });
    await decoder.tracks.ready;
    var track = decoder.tracks.selectedTrack;
    var frameCount = track ? (track.frameCount || 0) : 0;

    if (frameCount <= 1) {
      try { decoder.close(); } catch (error) { /* 忽略 */ }
      return { blob: await stillToPng(bytes, mime), ext: 'png', frames: 1 };
    }

    var durations = parseWebpDurations(bytes);
    var canvas = document.createElement('canvas');
    var context = canvas.getContext('2d', { willReadFrequently: true });
    var encoder = window.gifenc.GIFEncoder();
    var width = 0;
    var height = 0;
    var hasAlpha = false;

    for (var index = 0; index < frameCount; index++) {
      var decoded;
      try {
        decoded = await decoder.decode({ frameIndex: index });
      } catch (error) {
        break;
      }

      var image = decoded.image;
      if (!width) {
        width = image.displayWidth || image.width;
        height = image.displayHeight || image.height;
        canvas.width = width;
        canvas.height = height;
      }
      context.clearRect(0, 0, width, height);
      context.drawImage(image, 0, 0, width, height);

      var rgba = context.getImageData(0, 0, width, height).data;
      var transparent = normalizeAlpha(rgba);
      if (index === 0) hasAlpha = transparent;

      // GIF 的透明靠调色板里的透明索引，不是自动的：
      // 必须用 rgba4444 + 一位 alpha 量化，再把 alpha=0 的项标成 transparentIndex，
      // 否则透明区域会按 RGB（多为 0,0,0）量化成实心黑色。
      var palette = window.gifenc.quantize(rgba, 255, { format: 'rgba4444', oneBitAlpha: true });
      var indexed = window.gifenc.applyPalette(rgba, palette, 'rgba4444');

      var transparentIndex = -1;
      if (hasAlpha) {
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

      var delay = image.duration ? Math.round(image.duration / 1000) : 0;
      if ((!delay || delay <= 0) && durations[index]) delay = durations[index];
      if (!delay || delay <= 0) delay = 100;

      var options = { palette: palette, delay: delay };
      if (transparentIndex >= 0) {
        options.transparent = true;
        options.transparentIndex = transparentIndex;
        // 每帧绘制前把上一帧恢复成透明，避免透明区域叠出残影
        options.dispose = 2;
      }

      encoder.writeFrame(indexed, width, height, options);
      if (image.close) image.close();
    }

    try { decoder.close(); } catch (error) { /* 忽略 */ }
    encoder.finish();

    return { blob: new Blob([encoder.bytes()], { type: 'image/gif' }), ext: 'gif', frames: frameCount };
  }

  /** 转换单个文件：读虚拟主机 → 转码 → POST 回虚拟主机由宿主落盘 */
  async function convertOne(fileName, outName) {
    var response = await fetch(FILES_ORIGIN + '/in/' + encodeURIComponent(fileName));
    if (!response.ok) throw new Error('读取临时文件失败：HTTP ' + response.status);

    var bytes = new Uint8Array(await response.arrayBuffer());
    var format = sniffFormat(bytes);
    var mime = mimeOf(format);
    var result;

    if (format === 'gif') {
      result = { blob: new Blob([bytes], { type: 'image/gif' }), ext: 'gif', frames: 0 };
    } else if (format === 'unknown') {
      throw new Error('无法识别的图片格式');
    } else if (format === 'webp') {
      // 由 ImageDecoder 自己判断帧数：单帧转 PNG，多帧转 GIF。
      // 不能用文件名后缀判断，抖音 CDN 的 .awebp 落到本地后已统一成 .webp。
      try {
        result = await animatedToGif(bytes, mime);
      } catch (error) {
        result = { blob: await stillToPng(bytes, mime), ext: 'png', frames: 1 };
      }
    } else {
      // png / jpg 一定是静态图，不必走多帧探测
      result = { blob: await stillToPng(bytes, mime), ext: 'png', frames: 1 };
    }

    var target = outName.replace(/\.[a-z0-9]+$/i, '') + '.' + result.ext;
    var upload = await fetch(FILES_ORIGIN + '/out/' + encodeURIComponent(target), {
      method: 'POST',
      headers: { 'content-type': result.blob.type || 'application/octet-stream' },
      body: result.blob
    });

    if (!upload.ok) throw new Error('回传转换结果失败：HTTP ' + upload.status);
    return { file: target, ext: result.ext, frames: result.frames };
  }

  var state = {
    phase: 'idle',
    busy: false,
    items: [],
    error: '',
    page: 0
  };

  var api = {
    state: state,

    /** 分页拉取收藏表情清单 */
    fetchList: async function () {
      if (state.busy) return;
      state.busy = true;
      state.phase = 'fetching';
      state.error = '';
      state.items = [];
      state.page = 0;
      post({ type: 'douyin-status', phase: 'fetching', message: '正在分页读取收藏表情…' });

      try {
        var items = await fetchAll(function (count, page) {
          state.page = page;
          post({ type: 'douyin-progress', phase: 'fetching', page: page, count: count });
        });
        state.items = items;
        state.phase = 'ready';
        post({ type: 'douyin-list', items: items });
      } catch (error) {
        state.phase = 'error';
        state.error = String((error && error.message) || error);
        post({ type: 'douyin-error', phase: 'fetching', message: state.error });
      } finally {
        state.busy = false;
      }
    },

    /** 批量把临时目录里的原图转成 GIF/PNG */
    convertAll: async function (jobs, mode) {
      if (state.busy) return;
      state.busy = true;
      state.phase = 'converting';
      var done = 0;
      var failed = 0;

      for (var index = 0; index < jobs.length; index++) {
        var job = jobs[index];
        try {
          if (mode === 'original') {
            post({ type: 'douyin-convert', index: index, done: done, failed: failed, total: jobs.length, file: job.out, error: '' });
          } else {
            var result = await convertOne(job.src, job.out);
            done++;
            post({ type: 'douyin-convert', index: index, done: done, failed: failed, total: jobs.length, file: result.file, error: '' });
          }
        } catch (error) {
          failed++;
          post({ type: 'douyin-convert', index: index, done: done, failed: failed, total: jobs.length, file: '', error: String((error && error.message) || error) });
        }
      }

      state.phase = 'converted';
      state.busy = false;
      post({ type: 'douyin-converted', done: done, failed: failed, total: jobs.length });
    }
  };

  window.__memesyncDouyin = api;
  post({ type: 'douyin-ready' });

  // 通道自检：宿主能拦下这个请求并返回带 CORS 的响应，转码才可能成功。
  // 拿不到 pong 就说明拦截器/CORS 有一环没生效，界面会直接显示"通道异常"。
  (async function () {
    try {
      var response = await fetch(FILES_ORIGIN + '/ping', { cache: 'no-store' });
      var text = await response.text();
      post({
        type: 'douyin-channel',
        ok: response.ok && text === 'pong',
        detail: 'HTTP ' + response.status + (text === 'pong' ? '' : ' / ' + text.slice(0, 40))
      });
    } catch (error) {
      post({ type: 'douyin-channel', ok: false, detail: String((error && error.message) || error) });
    }
  })();
})();

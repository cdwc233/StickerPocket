/*
 * StickerPocket · WebM(VP9) 解复用与 WebCodecs 解码
 *
 * 逐帧 seek 提取画面每帧约 9.5ms，而整条流解码只要十几毫秒。这个模块负责：
 *   1. 从 EBML 容器里取出 VP9 帧数据（WebCodecs 不做容器解析）；
 *   2. 用 VideoDecoder 解出全部帧；
 *   3. 单独解 alpha 侧流（WebM 的透明信息在 BlockAddID=1 的附加块里，与主比特流分离）。
 *
 * 注意：VideoDecoder 只在安全上下文（https / localhost）暴露，
 * 因此承载本脚本的页面必须通过虚拟主机以 https 加载，不能用 about:blank。
 */
(function () {
  'use strict';

  var ID = {
    Segment: 0x18538067,
    Tracks: 0x1654AE6B,
    TrackEntry: 0xAE,
    TrackNumber: 0xD7,
    TrackType: 0x83,
    CodecID: 0x86,
    DefaultDuration: 0x23E383,
    Video: 0xE0,
    PixelWidth: 0xB0,
    PixelHeight: 0xBA,
    AlphaMode: 0x53C0,
    Cluster: 0x1F43B675,
    Timestamp: 0xE7,
    SimpleBlock: 0xA3,
    BlockGroup: 0xA0,
    Block: 0xA1,
    ReferenceBlock: 0xFB,
    BlockAdditions: 0x75A1,
    BlockMore: 0xA6,
    BlockAddID: 0xEE,
    BlockAdditional: 0xA5
  };

  /** 单条流最多解码这么多帧：超出后走逐帧 seek，避免一次性占用过多内存。 */
  var MAX_DECODE_FRAMES = 240;

  /** EBML 元素 ID 自带长度标记，直接读原值。 */
  function readId(view, offset) {
    var first = view.getUint8(offset);
    var length = 0;
    for (var bit = 0; bit < 8; bit++) {
      if (first & (0x80 >> bit)) { length = bit + 1; break; }
    }
    if (length === 0 || length > 4) return null;

    var id = 0;
    for (var index = 0; index < length; index++) id = id * 256 + view.getUint8(offset + index);
    return { id: id, length: length };
  }

  /** EBML 尺寸：vint，去掉长度标记位；未知长度返回 -1。 */
  function readSize(view, offset) {
    var first = view.getUint8(offset);
    var length = 0;
    for (var bit = 0; bit < 8; bit++) {
      if (first & (0x80 >> bit)) { length = bit + 1; break; }
    }
    if (length === 0 || length > 8) return null;

    var value = first & (0xFF >> length);
    var allOnes = value === (0xFF >> length);
    for (var index = 1; index < length; index++) {
      var byteValue = view.getUint8(offset + index);
      value = value * 256 + byteValue;
      if (byteValue !== 0xFF) allOnes = false;
    }

    return { size: allOnes ? -1 : value, length: length };
  }

  function readElement(view, offset) {
    if (offset >= view.byteLength) return null;
    var id = readId(view, offset);
    if (!id) return null;
    var size = readSize(view, offset + id.length);
    if (!size) return null;

    return {
      id: id.id,
      dataStart: offset + id.length + size.length,
      size: size.size,
      next: size.size < 0 ? -1 : offset + id.length + size.length + size.size
    };
  }

  function readUint(view, start, length) {
    var value = 0;
    for (var index = 0; index < length; index++) value = value * 256 + view.getUint8(start + index);
    return value;
  }

  function readString(view, start, length) {
    var chars = [];
    for (var index = 0; index < length; index++) {
      chars.push(String.fromCharCode(view.getUint8(start + index)));
    }
    return chars.join('').replace(/\0+$/, '');
  }

  function eachChild(view, start, end, visit) {
    var offset = start;
    while (offset < end) {
      var element = readElement(view, offset);
      if (!element) return;
      if (element.size < 0) {
        if (visit(element) === false) return;
        offset = element.dataStart;
        continue;
      }
      if (visit(element) === false) return;
      offset = element.next;
    }
  }

  /** SimpleBlock / Block 头部：轨道号(vint) + 相对时间(int16) + flags。 */
  function readBlockHeader(view, start) {
    var offset = start;
    var first = view.getUint8(offset);
    var length = 0;
    for (var bit = 0; bit < 8; bit++) {
      if (first & (0x80 >> bit)) { length = bit + 1; break; }
    }
    if (length === 0) return null;

    var mask = 0xFF >> length;
    var track = first & mask;
    for (var index = 1; index < length; index++) {
      track = track * 256 + view.getUint8(offset + index);
    }
    offset += length;

    var relative = (view.getUint8(offset) << 8) | view.getUint8(offset + 1);
    if (relative & 0x8000) relative -= 0x10000;
    offset += 2;

    var flags = view.getUint8(offset);
    offset += 1;

    return { track: track, relative: relative, keyframe: (flags & 0x80) !== 0, dataStart: offset };
  }

  /** 解析容器：取 VP9 视频轨的分块，并记录每帧的 alpha 附加块范围。 */
  function parse(bytes) {
    var view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    var result = {
      track: 0, codec: '', width: 0, height: 0, alphaMode: 0,
      defaultDurationNs: 0, blocks: [], alphaBlocks: 0, clusters: 0
    };

    var segmentStart = -1;
    var segmentEnd = bytes.length;

    eachChild(view, 0, bytes.length, function (element) {
      if (element.id !== ID.Segment) return true;
      segmentStart = element.dataStart;
      segmentEnd = element.size < 0 ? bytes.length : element.next;
      return false;
    });

    if (segmentStart < 0) throw new Error('不是有效的 WebM 文件');

    var videoTrack = 0;

    eachChild(view, segmentStart, segmentEnd, function (element) {
      if (element.id === ID.Tracks) {
        eachChild(view, element.dataStart, element.next, function (entry) {
          if (entry.id !== ID.TrackEntry) return true;

          var number = 0, type = 0, codec = '';
          eachChild(view, entry.dataStart, entry.next, function (field) {
            if (field.id === ID.TrackNumber) number = readUint(view, field.dataStart, field.size);
            else if (field.id === ID.TrackType) type = readUint(view, field.dataStart, field.size);
            else if (field.id === ID.CodecID) codec = readString(view, field.dataStart, field.size);
            else if (field.id === ID.DefaultDuration) {
              result.defaultDurationNs = readUint(view, field.dataStart, field.size);
            } else if (field.id === ID.Video) {
              eachChild(view, field.dataStart, field.next, function (video) {
                if (video.id === ID.PixelWidth) result.width = readUint(view, video.dataStart, video.size);
                else if (video.id === ID.PixelHeight) result.height = readUint(view, video.dataStart, video.size);
                else if (video.id === ID.AlphaMode) result.alphaMode = readUint(view, video.dataStart, video.size);
                return true;
              });
            }
            return true;
          });

          if (type === 1 && codec.indexOf('VP9') >= 0 && videoTrack === 0) {
            videoTrack = number;
            result.track = number;
            result.codec = codec;
          }
          return true;
        });
        return true;
      }

      if (element.id === ID.Cluster && videoTrack > 0 && element.size >= 0) {
        result.clusters++;
        var clusterTime = 0;
        eachChild(view, element.dataStart, element.next, function (child) {
          if (child.id === ID.Timestamp) {
            clusterTime = readUint(view, child.dataStart, child.size);
            return true;
          }

          if (child.id === ID.SimpleBlock) {
            var header = readBlockHeader(view, child.dataStart);
            if (!header || header.track !== videoTrack) return true;
            result.blocks.push({
              time: clusterTime + header.relative,
              key: header.keyframe,
              start: header.dataStart,
              end: child.next
            });
            return true;
          }

          if (child.id === ID.BlockGroup) {
            var hasReference = false;
            var blockStart = -1, blockEnd = -1;
            var alphaStart = -1, alphaEnd = -1;

            eachChild(view, child.dataStart, child.next, function (inner) {
              if (inner.id === ID.Block) {
                blockStart = inner.dataStart;
                blockEnd = inner.next;
              } else if (inner.id === ID.ReferenceBlock) {
                hasReference = true;
              } else if (inner.id === ID.BlockAdditions) {
                eachChild(view, inner.dataStart, inner.next, function (more) {
                  if (more.id !== ID.BlockMore) return true;
                  var addId = 0, addStart = -1, addEnd = -1;
                  eachChild(view, more.dataStart, more.next, function (item) {
                    if (item.id === ID.BlockAddID) addId = readUint(view, item.dataStart, item.size);
                    else if (item.id === ID.BlockAdditional) {
                      addStart = item.dataStart;
                      addEnd = item.next;
                    }
                    return true;
                  });
                  if (addStart >= 0 && addId === 1) {
                    alphaStart = addStart;
                    alphaEnd = addEnd;
                  }
                  return true;
                });
              }
              return true;
            });

            if (blockStart >= 0) {
              var blockHeader = readBlockHeader(view, blockStart);
              if (blockHeader && blockHeader.track === videoTrack) {
                result.blocks.push({
                  time: clusterTime + blockHeader.relative,
                  // BlockGroup 的关键帧由「没有 ReferenceBlock」判定。
                  key: !hasReference,
                  start: blockHeader.dataStart,
                  end: blockEnd,
                  alphaStart: alphaStart,
                  alphaEnd: alphaEnd
                });
                if (alphaStart >= 0) result.alphaBlocks++;
              }
            }
            return true;
          }

          return true;
        });
      }

      return true;
    });

    return result;
  }

  function chooseConfig(width, height) {
    var candidates = ['vp09.00.10.08', 'vp09.00.20.08', 'vp09.00.30.08', 'vp09.00.40.08'];
    return (async function () {
      for (var index = 0; index < candidates.length; index++) {
        try {
          var support = await VideoDecoder.isConfigSupported({
            codec: candidates[index], codedWidth: width, codedHeight: height
          });
          if (support.supported) return support.config;
        } catch (error) {
          // 继续尝试下一个 profile
        }
      }

      return null;
    })();
  }

  /** 解出指定流（主视频或 alpha）的全部帧，按时间戳升序返回。 */
  function decodeFrames(bytes, info, config, alphaOnly) {
    return new Promise(function (resolve, reject) {
      var frames = [];

      var decoder = new VideoDecoder({
        output: function (frame) { frames.push(frame); },
        error: function (error) {
          reject(new Error(String((error && error.message) || error)));
        }
      });

      try {
        decoder.configure(config);
      } catch (error) {
        reject(error);
        return;
      }

      var submitted = 0;
      for (var index = 0; index < info.blocks.length; index++) {
        var block = info.blocks[index];
        var start = alphaOnly ? block.alphaStart : block.start;
        var end = alphaOnly ? block.alphaEnd : block.end;
        if (start === undefined || start < 0) continue;

        decoder.decode(new EncodedVideoChunk({
          type: block.key ? 'key' : 'delta',
          timestamp: Math.round(block.time * 1000),
          data: new Uint8Array(bytes.buffer, bytes.byteOffset + start, end - start)
        }));
        submitted++;
      }

      if (submitted === 0) {
        try { decoder.close(); } catch (ignored) { }
        resolve([]);
        return;
      }

      decoder.flush().then(function () {
        try { decoder.close(); } catch (ignored) { }
        frames.sort(function (a, b) { return a.timestamp - b.timestamp; });
        resolve(frames);
      }, function (error) {
        try { decoder.close(); } catch (ignored) { }
        for (var index = 0; index < frames.length; index++) frames[index].close();
        reject(error);
      });
    });
  }

  /** 主视频帧 → 紧密排布的 RGBA（copyTo 支持显式转 RGB 格式）。 */
  async function frameToRgba(frame, width, height) {
    var buffer = new Uint8Array(width * height * 4);
    var layout = await frame.copyTo(buffer, { format: 'RGBA' });
    var plane = layout && layout.length > 0 ? layout[0] : null;
    if (!plane || (plane.offset === 0 && plane.stride === width * 4)) return buffer;

    var packed = new Uint8Array(width * height * 4);
    for (var row = 0; row < height; row++) {
      packed.set(
        buffer.subarray(plane.offset + row * plane.stride, plane.offset + row * plane.stride + width * 4),
        row * width * 4);
    }
    return packed;
  }

  /**
   * alpha 帧 → 遮罩。不带 format 参数，按原生 I420 拷贝，
   * Y 平面就是 alpha（与 Chromium 内部处理 VP9 alpha 的方式一致）。
   */
  async function frameToMask(frame, width, height) {
    var ySize = width * height;
    var chroma = Math.ceil(width / 2) * Math.ceil(height / 2);
    var buffer = new Uint8Array(ySize + 2 * chroma);

    var layout;
    try {
      layout = await frame.copyTo(buffer);
    } catch (error) {
      // 少数实现要求显式尺寸，退化为画布取灰度
      return await maskViaCanvas(frame, width, height);
    }

    var plane = layout && layout.length > 0 ? layout[0] : null;
    if (!plane)  {
      return buffer.subarray(0, ySize);
    }

    if (plane.offset === 0 && plane.stride === width) {
      return buffer.subarray(0, ySize);
    }

    var mask = new Uint8Array(ySize);
    for (var row = 0; row < height; row++) {
      mask.set(
        buffer.subarray(plane.offset + row * plane.stride, plane.offset + row * plane.stride + width),
        row * width);
    }
    return mask;
  }

  function maskViaCanvas(frame, width, height) {
    var canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    var context = canvas.getContext('2d', { willReadFrequently: true });
    context.clearRect(0, 0, width, height);
    context.drawImage(frame, 0, 0, width, height);
    var data = context.getImageData(0, 0, width, height).data;
    var mask = new Uint8Array(width * height);
    for (var pixel = 0; pixel < width * height; pixel++) mask[pixel] = data[pixel * 4];
    return Promise.resolve(mask);
  }

  window.TelegramWebm = {
    maxFrames: MAX_DECODE_FRAMES,
    parse: parse,
    chooseConfig: chooseConfig,
    decodeFrames: decodeFrames,
    frameToRgba: frameToRgba,
    frameToMask: frameToMask
  };
})();

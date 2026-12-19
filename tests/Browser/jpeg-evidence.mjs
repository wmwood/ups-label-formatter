import assert from 'node:assert/strict';
import jpeg from 'jpeg-js';
import zxing from '@zxing/library';

function sample(image, x, y) {
  const index = (Math.round(y) * image.width + Math.round(x)) * 4;
  return image.data.subarray(index, index + 3);
}

const brightness = (color) => (color[0] + color[1] + color[2]) / 3;

export function verifyPrint(bytes, label, fileName) {
  const jfif = [0xff, 0xd8, 0xff, 0xe0];
  assert.deepEqual([...bytes.subarray(0, 4)], jfif, fileName + ' JPEG APP0 marker');
  assert.equal(bytes.toString('ascii', 6, 11), 'JFIF\0');
  assert.equal(bytes[13], 1, 'density unit is inches');
  assert.deepEqual([bytes.readUInt16BE(14), bytes.readUInt16BE(16)], [300, 300]);

  const image = jpeg.decode(bytes, { useTArray: true });
  assert.deepEqual([image.width, image.height], [1200, 1800], fileName);
  const [width, height] = label.uprightSize;
  const scale = Math.min(1124 / width, 1724 / height);
  const left = (1200 - width * scale) / 2;
  const top = (1800 - height * scale) / 2;
  const right = 1200 - left;
  const bottom = 1800 - top;

  // Inspect four edges and their exterior. The small tolerance allows JPEG bleed and subpixel fit.
  for (const fraction of [0.12, 0.27, 0.48, 0.73, 0.88]) {
    const x = left + (right - left) * fraction;
    const y = top + (bottom - top) * fraction;
    for (const [edgeX, edgeY, deltaX, deltaY] of [
      [left, y, 1, 0],
      [right - 1, y, -1, 0],
      [x, top, 0, 1],
      [x, bottom - 1, 0, -1],
    ]) {
      const border = sample(image, edgeX + deltaX * 2, edgeY + deltaY * 2);
      const exterior = sample(image, edgeX - deltaX * 4, edgeY - deltaY * 4);
      assert.ok(brightness(border) < 105, fileName + ' complete border at proportional fit');
      assert.ok(brightness(exterior) > 245, fileName + ' white margin adjacent to border');
    }
  }
  for (let y = 0; y < image.height; y += 4) {
    for (let x = 0; x < image.width; x += 4) {
      if (x < left - 4 || y < top - 4 || x >= right + 4 || y >= bottom + 4) {
        assert.ok(
          brightness(sample(image, x, y)) > 245,
          fileName + ' exterior excludes stray marks',
        );
      }
    }
  }

  for (const marker of label.landmarks) {
    const [x1, y1, x2, y2] = marker.bounds;
    const color = sample(image, left + ((x1 + x2) / 2) * scale, top + ((y1 + y2) / 2) * scale);
    assert.ok(
      marker.rgb.every((channel, i) => Math.abs(channel - color[i]) < 45),
      fileName + ' upright landmark ' + marker.name,
    );
  }

  const grayscale = new Uint8ClampedArray(image.width * image.height);
  for (let i = 0; i < grayscale.length; i++) {
    const offset = i * 4;
    grayscale[i] = (image.data[offset] + 2 * image.data[offset + 1] + image.data[offset + 2]) >> 2;
  }
  const source = new zxing.RGBLuminanceSource(grayscale, image.width, image.height);
  const bitmap = new zxing.BinaryBitmap(new zxing.HybridBinarizer(source));
  assert.equal(new zxing.Code128Reader().decode(bitmap).getText(), label.barcode.value, fileName);
}

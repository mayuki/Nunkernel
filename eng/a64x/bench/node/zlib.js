// zlib and buffers (C code, memory copies)
const zlib = require('zlib');
let s = '';
for (let i = 0; i < 60000; i++) s += 'line ' + i + ' of some text that compresses, ' + (i * 2654435761 % 1000) + '\n';
const raw = Buffer.from(s);
const gz = zlib.gzipSync(raw, { level: 6 });
const back = zlib.gunzipSync(gz);
const br = zlib.brotliCompressSync(raw.subarray(0, 400000));
console.log(raw.length, gz.length, back.equals(raw), br.length, zlib.brotliDecompressSync(br).length);

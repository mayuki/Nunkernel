// Runs the SIMD case module on V8 and writes the case file with V8's results (see SimdConformanceTests).
// usage: node simd-expected.mjs <simd-cases.input> <simd-cases.bin.gz>
import { readFileSync, writeFileSync } from "node:fs";
import { gzipSync } from "node:zlib";

const [input, output] = process.argv.slice(2);
const data = readFileSync(input);
let pos = 0;
const magic = data.toString("latin1", 0, 8);
if (magic !== "NKSIMD01") throw new Error("not a SIMD case input file");
pos = 8;
const u32 = () => { const v = data.readUInt32LE(pos); pos += 4; return v; };
const moduleLength = u32();
const moduleBytes = data.subarray(pos, pos + moduleLength);
pos += moduleLength;
const functionCount = u32();
const functions = [];
for (let f = 0; f < functionCount; f++) {
  functions.push({ sub: data.readUInt16LE(pos), stores: data[pos + 3] !== 0 });
  pos += 4;
}
const caseCount = u32();
const inputSize = u32();
const inputs = [];
for (let c = 0; c < caseCount; c++) {
  inputs.push(data.subarray(pos, pos + inputSize));
  pos += inputSize;
}

const { exports } = new WebAssembly.Instance(new WebAssembly.Module(moduleBytes), {});
const memory = new Uint8Array(exports.memory.buffer);
const results = [];
for (let f = 0; f < functionCount; f++) {
  const fn = exports[`f${f}`];
  const [at, length] = functions[f].stores ? [384, 32] : [128, 16];
  for (let c = 0; c < caseCount; c++) {
    memory.set(inputs[c], 0);
    fn();
    results.push(Buffer.from(memory.subarray(at, at + length)));
  }
}
writeFileSync(output, gzipSync(Buffer.concat([data, ...results]), { level: 9 }));
console.log(`${functionCount} functions, ${caseCount} cases: ${output}`);

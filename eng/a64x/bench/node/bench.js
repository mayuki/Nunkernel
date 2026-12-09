// A workload for V8 in the guest: interpreter, baseline and optimizing compiler, GC, regexps, typed arrays, JSON
const t0 = Date.now();
function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
let out = [];
out.push(fib(30));
// objects and maps
const m = new Map();
for (let i = 0; i < 200000; i++) m.set('k' + (i % 5000), (m.get('k' + (i % 5000)) || 0) + i);
out.push(m.size, m.get('k42'));
// arrays, sort, closures
const a = Array.from({ length: 200000 }, (_, i) => (i * 7919) % 100003);
a.sort((x, y) => x - y);
out.push(a[1000], a.reduce((s, x) => s + x, 0));
// strings, regexps, JSON
let s = '';
for (let i = 0; i < 20000; i++) s += i.toString(36) + ',';
out.push(s.length, (s.match(/[a-z]+\d/g) || []).length);
const j = JSON.stringify(Array.from({ length: 20000 }, (_, i) => ({ id: i, v: i * 1.5, t: 'x' + i })));
out.push(j.length, JSON.parse(j)[777].v);
// typed arrays and floating point
const f = new Float64Array(500000);
for (let i = 0; i < f.length; i++) f[i] = Math.sin(i * 0.001) * Math.sqrt(i + 1);
let acc = 0; for (let i = 0; i < f.length; i++) acc += f[i] * 1.000001;
out.push(acc.toFixed(6));
// a hash by hand over bytes
const b = new Uint8Array(1 << 20); for (let i = 0; i < b.length; i++) b[i] = (i * 31) & 255;
let h = 2166136261 >>> 0; for (let i = 0; i < b.length; i++) { h ^= b[i]; h = Math.imul(h, 16777619) >>> 0; }
out.push(h);
// promises and async
(async () => { let n = 0; for (let i = 0; i < 20000; i++) n += await Promise.resolve(i & 3); out.push(n);
  console.log(out.join(' ')); console.log('elapsed ms', Date.now() - t0); })();

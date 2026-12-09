// Threads: two workers and the main thread, a shared counter (atomics), messages
const { Worker, isMainThread, parentPort, workerData } = require('worker_threads');
if (isMainThread) {
  const sab = new SharedArrayBuffer(16);
  const a = new Int32Array(sab);
  let done = 0, sum = 0;
  for (let w = 0; w < 2; w++) {
    const wk = new Worker(__filename, { workerData: { sab, w } });
    wk.on('message', m => { sum += m; if (++done === 2) console.log(Atomics.load(a, 0), sum); });
  }
  for (let i = 0; i < 200000; i++) Atomics.add(a, 0, 1);
} else {
  const a = new Int32Array(workerData.sab);
  let s = 0;
  for (let i = 0; i < 200000; i++) { Atomics.add(a, 0, 1); s = (s + i * (workerData.w + 1)) % 1000003; }
  parentPort.postMessage(s);
}

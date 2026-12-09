// Much code compiled and run once or a few times, as an application's start is: functions made from text
let total = 0;
for (let i = 0; i < 3000; i++) {
  const body = `let s = ${i}; for (let k = 0; k < 200; k++) { s = (s * 31 + k * ${i % 7 + 1}) % 1000003; if (s & ${1 << (i % 5)}) s += ${i % 11}; } return s + a.length + (b ? b.x : 0);`;
  const f = new Function('a', 'b', body);
  total += f('abc', { x: i }) + f([1, 2], null);
}
// and a parser's kind of work: a small tokenizer over its own source, many times
const src = require('fs').readFileSync(__filename, 'utf8');
let tokens = 0;
for (let r = 0; r < 200; r++) for (const m of src.matchAll(/[A-Za-z_]\w*|\d+|\S/g)) tokens += m[0].length & 3;
console.log(total, tokens);

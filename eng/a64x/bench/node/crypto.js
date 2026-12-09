// Node's crypto (OpenSSL's own machine code: SHA, AES, big numbers)
const crypto = require('crypto');
const data = Buffer.alloc(8 << 20, 7);
const out = [];
for (const h of ['sha256', 'sha1', 'sha512', 'md5']) out.push(crypto.createHash(h).update(data).digest('hex').slice(0, 16));
const key = crypto.scryptSync('password', 'salt', 32, { N: 1024 });
const iv = Buffer.alloc(12, 1);
const c = crypto.createCipheriv('aes-256-gcm', key, iv);
const enc = Buffer.concat([c.update(data), c.final()]);
out.push(enc.length, c.getAuthTag().toString('hex'));
const d = crypto.createDecipheriv('aes-256-gcm', key, iv); d.setAuthTag(c.getAuthTag());
out.push(Buffer.concat([d.update(enc), d.final()]).equals(data));
const { publicKey, privateKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
const sig = crypto.sign('sha256', data.subarray(0, 4096), privateKey);
out.push(crypto.verify('sha256', data.subarray(0, 4096), publicKey, sig));
out.push(crypto.pbkdf2Sync('secret', 'salt', 20000, 32, 'sha256').toString('hex').slice(0, 16));
console.log(out.join(' '));

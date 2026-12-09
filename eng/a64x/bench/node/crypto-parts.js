// The parts of crypto.js, each timed
const crypto = require('crypto');
const data = Buffer.alloc(8 << 20, 7);
const t = (label, f) => { const s = process.hrtime.bigint(); const r = f(); console.log(label, Number((process.hrtime.bigint() - s) / 1000000n), 'ms', String(r).slice(0, 16)); return r; };
for (const h of ['sha256', 'sha1', 'sha512', 'md5', 'sha3-256']) t(h, () => crypto.createHash(h).update(data).digest('hex'));
const key = t('scrypt', () => crypto.scryptSync('password', 'salt', 32, { N: 1024 }));
const iv = Buffer.alloc(12, 1);
let c, enc;
t('aes-gcm enc', () => { c = crypto.createCipheriv('aes-256-gcm', key, iv); enc = Buffer.concat([c.update(data), c.final()]); return enc.length; });
t('aes-gcm dec', () => { const d = crypto.createDecipheriv('aes-256-gcm', key, iv); d.setAuthTag(c.getAuthTag()); return Buffer.concat([d.update(enc), d.final()]).equals(data); });
t('chacha', () => { const k = crypto.createCipheriv('chacha20-poly1305', key, iv); return Buffer.concat([k.update(data), k.final()]).length; });
const { publicKey, privateKey } = t('ec keygen', () => crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' }));
const sig = t('ec sign', () => crypto.sign('sha256', data.subarray(0, 4096), privateKey));
t('ec verify', () => crypto.verify('sha256', data.subarray(0, 4096), publicKey, sig));
t('pbkdf2', () => crypto.pbkdf2Sync('secret', 'salt', 20000, 32, 'sha256').toString('hex'));
t('rsa keygen', () => crypto.generateKeyPairSync('rsa', { modulusLength: 1024 }).publicKey.type);
t('x25519', () => { const a = crypto.generateKeyPairSync('x25519'), b = crypto.generateKeyPairSync('x25519'); return crypto.diffieHellman({ privateKey: a.privateKey, publicKey: b.publicKey }).length; });

// Reproduce with node scripts/pinyin.cjs /path/to/node_modules/pinyin-pro (3.29.5).
const { pinyin } = require(process.argv[2]);
const lines = [];
for (let code = 0x3400; code <= 0x9fff; code++) {
    const c = String.fromCharCode(code);
    const reading = pinyin(c, { toneType: 'none', v: true });
    if (/^[a-z]+$/.test(reading)) lines.push(c + '\t' + reading);
}
require('node:fs').writeFileSync('src/Data/Pinyin.txt', lines.join('\n') + '\n');

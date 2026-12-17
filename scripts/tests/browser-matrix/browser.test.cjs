const assert = require('node:assert/strict');
const test = require('node:test');
const { waitForPort } = require('./browser.cjs');

test('Yandex startup waits for a complete readable DevTools port', async () => {
    const reads = ['ENOENT', 'EBUSY', '', '12', '65536\n', '41021\r\n/devtools/browser/example'];
    const port = await waitForPort('DevToolsActivePort', () => {
        const value = reads.shift();
        if (value === undefined) throw Error('Unexpected extra read');
        if (value.startsWith('E')) throw Object.assign(Error(value), { code: value });
        return value;
    });
    assert.equal(port, 41021);
});

test('Yandex startup reports permission failures immediately', async () => {
    const denied = Object.assign(Error('Permission denied'), { code: 'EACCES' });
    await assert.rejects(waitForPort('DevToolsActivePort', () => {
        throw denied;
    }), denied);
});

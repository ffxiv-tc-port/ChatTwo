// 離線測試：網頁介面前端的純邏輯（輸入法 Enter 判斷、SSE 解析、介面語言）。不需要瀏覽器與遊戲。
// 執行：node --test tests/WebFrontendTests/frontend.test.mjs   （Node 23.6 以上直接載入 .ts）
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isImeEnter } from '../../ChatTwo/Http/Frontend/src/lib/ime.ts';
import { SseParser } from '../../ChatTwo/Http/Frontend/src/lib/sse.ts';
import { pickLanguage } from '../../ChatTwo/Http/Frontend/src/lib/i18n.ts';

test('plain Enter sends', () => {
    assert.equal(isImeEnter({ isComposing: false, keyCode: 13 }, false), false);
});

test('Chrome/Firefox: Enter while composing belongs to the IME', () => {
    assert.equal(isImeEnter({ isComposing: true, keyCode: 229 }, true), true);
    assert.equal(isImeEnter({ isComposing: true, keyCode: 13 }, true), true);
});

test('Safari: compositionend already fired, keydown still has keyCode 229', () => {
    assert.equal(isImeEnter({ isComposing: false, keyCode: 229 }, false), true);
});

test('browser without isComposing: compositionstart flag still blocks', () => {
    assert.equal(isImeEnter({ isComposing: false, keyCode: 13 }, true), true);
});

test('SSE parser: events, comments, CRLF, split chunks', () => {
    const p = new SseParser();
    assert.deepEqual(p.push(': keep-alive\n\n'), []);
    assert.deepEqual(p.push('event: new-message\nda'), []);
    assert.deepEqual(p.push('ta: {"a":1}\n\nevent: close\r\ndata: 0\r\n\r\n'), [
        { event: 'new-message', data: '{"a":1}' },
        { event: 'close', data: '0' },
    ]);
    assert.deepEqual(p.push('data: x\ndata: y\n\n'), [{ event: 'message', data: 'x\ny' }]);
});

test('language follows <html lang> (plugin), browser only as fallback', () => {
    assert.equal(pickLanguage('zh-Hant', 'en-US'), 'zh-Hant');
    assert.equal(pickLanguage('en', 'zh-TW'), 'en');
    assert.equal(pickLanguage('', 'zh-TW'), 'zh-Hant');
    assert.equal(pickLanguage(null, 'ja-JP'), 'en');
});

/** True when an Enter keydown belongs to the input method (confirming a Zhuyin/Pinyin candidate), not to "send". */
export function isImeEnter(e: { isComposing: boolean, keyCode: number }, composing: boolean): boolean {
    // Safari fires compositionend before the confirming keydown, which then reports isComposing=false but keyCode 229.
    return e.isComposing || composing || e.keyCode === 229;
}

// The server rewrites <html lang> to the plugin's language (RouteController.WithPageLanguage), so the page follows
// the plugin; the browser language is only a fallback for a page served without that attribute. Prerendering has
// no document and renders English, which hydration then replaces.

const strings = {
    en: {
        loginTitle: 'Chat 2 web interface',
        authCodeLabel: 'Auth code',
        authCodeHint: 'The auth code is shown in Chat 2 settings, Web Interface tab.',
        login: 'Log in',
        tabs: 'Tabs',
        openTabs: 'Open the tab list',
        closeTabs: 'Close the tab list',
        messagePlaceholder: 'Message',
        send: 'Send',
        locked: '(Locked)',
        channelSelect: 'Channel',
        connecting: 'Connecting...',
        reconnecting: 'Connection lost, reconnecting...',
        sendFailed: 'The message was not sent (HTTP {0}).',
        sendNetworkError: 'The message was not sent: cannot reach the game PC.',
        requestFailed: 'The game PC did not accept the request (HTTP {0}).',
        replyTell: 'Reply to this tell',
    },
    'zh-Hant': {
        loginTitle: 'Chat 2 網頁介面',
        authCodeLabel: '驗證碼',
        authCodeHint: '驗證碼在 Chat 2 設定的「網頁介面」頁。',
        login: '登入',
        tabs: '標籤頁',
        openTabs: '打開標籤頁清單',
        closeTabs: '收起標籤頁清單',
        messagePlaceholder: '輸入訊息',
        send: '送出',
        locked: '（已鎖定）',
        channelSelect: '頻道',
        connecting: '連線中…',
        reconnecting: '連線中斷，正在重新連線…',
        sendFailed: '訊息沒有送出（HTTP {0}）。',
        sendNetworkError: '訊息沒有送出：連不到遊戲電腦。',
        requestFailed: '遊戲電腦沒有接受這個操作（HTTP {0}）。',
        replyTell: '回覆這個人的悄悄話',
    },
} as const;

export type StringKey = keyof typeof strings.en;
type Lang = keyof typeof strings;

export function pickLanguage(htmlLang: string | null | undefined, browserLang: string | null | undefined): Lang {
    const lang = (htmlLang || browserLang || 'en').toLowerCase();
    return lang.startsWith('zh') ? 'zh-Hant' : 'en';
}

function currentLanguage(): Lang {
    if (typeof document === 'undefined')
        return 'en';
    return pickLanguage(document.documentElement.getAttribute('lang'), navigator.language);
}

export function t(key: StringKey, ...args: (string | number)[]): string {
    const text: string = strings[currentLanguage()][key] ?? strings.en[key];
    return text.replace(/\{(\d+)\}/g, (match, index) => (args[Number(index)] ?? match).toString());
}

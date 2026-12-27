import type { ChatTab } from "./chat.svelte";
import type { ConnectionState } from "./sse";

export const isChannelLocked: { locked: boolean } = $state({ locked: false });
// '?' until the server reports the current channel: unknown is shown as unknown, not as a channel name.
export const channelOptions: ChannelOption[] = $state([ { text: '?', value: 0, preview: true } ]);

export interface ChannelOption {
    text: string;
    value: number;
    preview: boolean;
}

export const selectedTab: { index: number } = $state({ index: 0 });
export const knownTabs: ChatTab[] = $state([]);
export const tabPaneState: { visible: boolean } = $state({ visible: true });
export const tabPaneAnimationState: { noAnimation: boolean } = $state({ noAnimation: true });
export const persistentTabPabeStateKey = 'chat2_tab_pane_visible';

export function openTabPane() {
    tabPaneState.visible = true;
    window.localStorage.setItem(persistentTabPabeStateKey, 'true');
}

export function closeTabPane() {
    tabPaneState.visible = false;
    window.localStorage.setItem(persistentTabPabeStateKey, 'false');
}

// Same breakpoint as the mobile block in static/start.css, where the tab list covers the whole screen.
export const mobileLayoutQuery = '((max-width: 600px) and (orientation: portrait)) or (max-height: 400px)';

export function isMobileLayout(): boolean {
    return typeof window !== 'undefined' && window.matchMedia(mobileLayoutQuery).matches;
}

export const connection: { state: ConnectionState } = $state({ state: 'connecting' });

// seq changes on every new error so a dismissed alert shows again for the next one.
export const requestError: { message: string, seq: number } = $state({ message: '', seq: 0 });

export function showRequestError(message: string) {
    requestError.message = message;
    requestError.seq++;
}

export function clearRequestError() {
    requestError.message = '';
}

export const chatInput: { content: string } = $state({ content: ''} );
export const messagesList: {
    element: HTMLElement | null,
    scrolledToBottom: boolean
} = $state({ element: null, scrolledToBottom: true });

export function scrollMessagesToBottom() {
    if (messagesList.element === null)
        return;

    messagesList.element.lastElementChild?.scrollIntoView();
}

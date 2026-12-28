import { channelOptions, isChannelLocked, selectedTab, knownTabs, chatInput, messagesList, scrollMessagesToBottom, connection, showRequestError, clearRequestError } from "$lib/shared.svelte";
import { WebPayloadType } from "$lib/payload";
import { SseClient } from "$lib/sse";
import { t } from "$lib/i18n";

interface ChatElements {
    messagesContainer: Element | null,
    messagesList: HTMLElement | null,

    timestampWidthProbe: HTMLElement | null,

    inputForm: Element | null,
}

// ref `DataStructure.Messages`
interface Messages {
    messages: MessageResponse[]
}

// ref `DataStructure.MessageResponse`
interface MessageResponse {
    id: string;
    timestamp: string;
    templates: Template[];
}

// ref `DataStructure.MessageTemplate`
interface Template {
    payloadType: WebPayloadType;
    content: string;
    iconId: number;
    color: number;
    // Part of a tell's sender name; missing means false.
    replyTarget?: boolean;
}

// ref `DataStructure.SwitchChannel`
interface SwitchChannel {
    channelName: Template[];
    channelValue: number;
    channelLocked: boolean;
}

// ref `DataStructure.ChannelList`
interface ChannelList {
    channels: {[key: string]: number};
}

// ref `DataStructure.ChatTab`
export interface ChatTab {
    name: string;
    index: number;
    unreadCount: number;
}

// ref `DataStructure.ChatTabList`
interface ChatTabList {
    tabs: ChatTab[];
}

// ref `DataStructure.ChatTabUnreadState`
interface ChatTabUnreadState {
    index: number;
    unreadCount: number;
}

// A request whose session expired is redirected to the login page; follow it there instead of treating the HTML as success.
function followLoginRedirect(response: Response): boolean {
    if (!response.redirected || new URL(response.url).pathname !== '/')
        return false;
    window.location.href = response.url;
    return true;
}

async function errorReason(response: Response): Promise<string> {
    try {
        const body = await response.json();
        return typeof body?.reason === 'string' ? body.reason : '';
    } catch {
        return '';
    }
}

/** POST for the channel, tab and reply switches; failures show in the warning area. True = accepted. */
export async function postJson(url: string, body: object): Promise<boolean> {
    try {
        const response = await fetch(url, {
            method: 'POST',
            headers: {
                'Accept': 'application/json',
                'Content-Type': 'application/json'
            },
            body: JSON.stringify(body)
        });
        if (followLoginRedirect(response))
            return false;
        if (!response.ok) {
            showRequestError((await errorReason(response)) || t('requestFailed', response.status));
            return false;
        }
        return true;
    } catch {
        showRequestError(t('sendNetworkError'));
        return false;
    }
}

// Only the message id goes to the game PC; it takes the name and world from its own copy of the message.
async function replyToTell(messageId: string) {
    if (await postJson('/tell', { id: messageId }))
        document.getElementById('chat-input')?.focus();
}

export class ChatTwoWeb {
    elements!: ChatElements;
    maxTimestampWidth: number = 0;

    sse!: SseClient;
    sending = false;

    constructor() {
        this.setupDOMElements();
        this.setupSSEConnection();
    }

    setupDOMElements() {
        this.elements = {
            messagesContainer: document.querySelector('#messages > .scroll-container')!,
            messagesList: document.getElementById('messages-list'),

            timestampWidthProbe: document.getElementById('timestamp-width-probe'),

            inputForm: document.querySelector('#input > form'),
        };
        messagesList.element = this.elements.messagesList;

        // add indicator signaling more messages below
        this.elements.messagesContainer?.addEventListener('scroll', (event) => {
            if (event.currentTarget === null)
                return;

            let parentElement = (event.currentTarget as HTMLDivElement).parentElement;
            if (!this.messagesAreScrolledToBottom()) {
                parentElement?.classList.add('more-messages');
            } else {
                parentElement?.classList.remove('more-messages');
            }
        });

        // adjust scroll when the window size changes; mostly for mobile (opening/closing the keyboard)
        window.addEventListener('resize', () => {
            if (messagesList.scrolledToBottom) {
                scrollMessagesToBottom();
            }
        })

        // handle message sending
        // The input is cleared only once the game accepted the line; a refused or failed send keeps it for editing.
        this.elements.inputForm?.addEventListener('submit', async (event) => {
            event.preventDefault();
            const message = chatInput.content;
            if (message.trim().length === 0 || message.length > 500 || this.sending) {
                return;
            }

            this.sending = true;
            try {
                const response = await fetch('/send', {
                    method: 'POST',
                    headers: {
                        'Accept': 'application/json',
                        'Content-Type': 'application/json'
                    },
                    body: JSON.stringify({ message })
                });
                if (followLoginRedirect(response))
                    return;

                if (response.ok) {
                    clearRequestError();
                    if (chatInput.content === message)
                        chatInput.content = '';
                    return;
                }

                showRequestError((await errorReason(response)) || t('sendFailed', response.status));
            } catch {
                showRequestError(t('sendNetworkError'));
            } finally {
                this.sending = false;
            }
        });
    }

    messagesAreScrolledToBottom() {
        if (this.elements.messagesContainer === null) {
            return messagesList.scrolledToBottom;
        }

        messagesList.scrolledToBottom =
            (
                this.elements.messagesContainer.scrollHeight -
                this.elements.messagesContainer.clientHeight -
                this.elements.messagesContainer.scrollTop
            ) < 1;

        return messagesList.scrolledToBottom;
    }

    updateChannelHint(channel: SwitchChannel) {
        // Set storage to the current lock state
        isChannelLocked.locked = channel.channelLocked;

        const channelElement = this.processTemplate(channel.channelName);
        if (!channelElement.firstChild)
            return;

        let channelName = (channelElement.firstChild as HTMLSpanElement).innerText;
        if (channel.channelLocked)
            channelName = `${t('locked')} ${channelName}`;

        channelOptions[0] = {text: channelName, value: 0, preview: true }
    }

    updateChannels(channelList: ChannelList) {
        channelOptions.length = 1;

        for (const [ label, channel ] of Object.entries(channelList.channels)) {
            channelOptions.push( { text: label, value: channel, preview: false } )
        }
    }

    // calculate timestamp width to ensure that all timestamps have the same width.
    // some typefaces have the same width across all number glyphs, others do not.
    // then there's AM/PM vs 24 hour, and so on
    calculateTimestampWidth(timestamp: string) {
        if (this.elements.timestampWidthProbe === null)
            return;

        this.elements.timestampWidthProbe.innerText = timestamp;
        if (this.elements.timestampWidthProbe.clientWidth > this.maxTimestampWidth) {
            this.maxTimestampWidth = this.elements.timestampWidthProbe.clientWidth;
            document.body.style.setProperty('--timestamp-width', (Math.ceil(this.maxTimestampWidth) + 1) + 'px');
        }
    }

    addMessage(messageData: MessageResponse) {
        if (this.elements.messagesList === null)
            return;

        const scrolledToBottom = this.messagesAreScrolledToBottom();
        this.calculateTimestampWidth(messageData.timestamp);

        const liMessage = document.createElement('li');
        const spanTimestamp = document.createElement('span');
        spanTimestamp.classList.add('timestamp');
        spanTimestamp.innerText = messageData.timestamp;

        const spanMessage = document.createElement('span');
        spanMessage.classList.add('message');
        spanMessage.appendChild(this.processTemplate(messageData.templates, messageData.id))

        liMessage.appendChild(spanTimestamp);
        liMessage.appendChild(spanMessage);
        this.elements.messagesList.appendChild(liMessage);

        if (scrolledToBottom) {
            scrollMessagesToBottom();
        }
    }

    processTemplate(templates: Template[], messageId?: string) {
        const frag = document.createDocumentFragment();

        for( const template of templates ) {
            const spanElement = document.createElement('span');
            switch (template.payloadType) {
                case WebPayloadType.RawText:
                    this.processTextTemplate(template, spanElement);
                    break;
                case WebPayloadType.CustomUri:
                    this.processUrlTemplate(template, spanElement);
                    break;
                case WebPayloadType.CustomEmote:
                    this.processEmote(template, spanElement);
                    break;
                case WebPayloadType.Icon:
                    this.processIcon(template, spanElement);
                    break;
                default:
                    continue;
            }

            if (template.replyTarget && messageId)
                this.makeReplyTarget(spanElement, messageId);

            frag.appendChild(spanElement);
        }

        return frag;
    }

    makeReplyTarget(spanElement: HTMLSpanElement, messageId: string) {
        spanElement.classList.add('tell-reply');
        spanElement.setAttribute('role', 'button');
        spanElement.tabIndex = 0;
        spanElement.title = t('replyTell');
        spanElement.addEventListener('click', () => replyToTell(messageId));
        spanElement.addEventListener('keydown', (event) => {
            if (event.key === 'Enter' || event.key === ' ') {
                event.preventDefault();
                replyToTell(messageId);
            }
        });
    }

    processTextTemplate(template: Template, spanElement: HTMLSpanElement) {
        spanElement.innerText = template.content;
        if (template.color !== 0)
        {
            this.processColor(template, spanElement);
        }
    }

    processUrlTemplate(template: Template, spanElement: HTMLSpanElement) {
        const urlElement = document.createElement('a');
        let url = template.content;
        if (!url.startsWith('https://') && !url.startsWith('http://')) {
            url = `https://${url}`;
        }

        urlElement.innerText = template.content;
        urlElement.href = encodeURI(url);
        urlElement.target = '_blank'

        if (template.color !== 0)
        {
            this.processColor(template, spanElement);
        }

        spanElement.appendChild(urlElement);
    }

    // converts a RGBA uint number to components
    processColor(template: Template, spanElement: HTMLSpanElement) {
        const r = (template.color & 0xFF000000) >>> 24;
        const g = (template.color & 0xFF0000) >>> 16;
        const b = (template.color & 0xFF00) >>> 8;
        const a = (template.color & 0xFF) / 255.0;

        spanElement.style.color = `rgba(${r}, ${g}, ${b}, ${a})`;
    }

    processEmote(template: Template, spanElement: HTMLSpanElement) {
        const imgElement = document.createElement('img');
        imgElement.src = `/emote/${template.content}`;

        spanElement.classList.add('emote-icon');
        spanElement.appendChild(imgElement);
    }

    processIcon(template: Template, spanElement: HTMLSpanElement) {
        spanElement.classList.add('gfd-icon');
        spanElement.classList.add(`gfd-icon-hq-${template.iconId}`);
    }

    clearAllMessages() {
        if (this.elements.messagesList === null)
            return;

        this.elements.messagesList.innerHTML = '';
    }

    setupSSEConnection() {
        this.sse = new SseClient('/sse', {
            onEvent: (event, data) => this.handleEvent(event, data),
            onState: (state) => connection.state = state,
            onLoggedOut: (url) => window.location.href = url,
        });
        this.sse.start();
    }

    // "close" needs no handling: the stream ends right after it and the client reconnects on its own.
    handleEvent(event: string, data: string) {
        if (!data)
            return;

        switch (event) {
            // new messages to be appended to the message list
            case 'new-message':
                this.addMessage(JSON.parse(data) as MessageResponse);
                break;

            // a bulk of new messages, with a clear of the message list beforehand
            case 'bulk-messages': {
                this.clearAllMessages();
                const messages = JSON.parse(data) as Messages;
                for (const message of messages.messages) {
                    this.addMessage(message);
                }
                break;
            }

            case 'channel-switched':
                this.updateChannelHint(JSON.parse(data) as SwitchChannel);
                break;

            // list of all channels
            case 'channel-list':
                this.updateChannels(JSON.parse(data) as ChannelList);
                break;

            // tab switched
            case 'tab-switched':
                selectedTab.index = (JSON.parse(data) as ChatTab).index;
                break;

            // list of all tabs
            case 'tab-list': {
                const chatTabList = JSON.parse(data) as ChatTabList;
                knownTabs.length = 0;
                for (const tab of chatTabList.tabs) {
                    knownTabs.push(tab);
                }
                break;
            }

            // the unread state of a specific tab has changed
            case 'tab-unread-state': {
                const chatTabUnreadState = JSON.parse(data) as ChatTabUnreadState;
                const tab = knownTabs.find((tab) => tab.index === chatTabUnreadState.index);
                if (tab) {
                    tab.unreadCount = chatTabUnreadState.unreadCount;
                } else {
                    console.error("Unable to find tab!", chatTabUnreadState);
                }
                break;
            }
        }
    }
}
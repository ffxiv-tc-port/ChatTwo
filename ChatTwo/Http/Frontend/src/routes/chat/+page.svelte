<script lang="ts">
    import { page } from '$app/state'
    import { Alert } from "@sveltestrap/sveltestrap";
    import { onMount } from 'svelte';
    import { ChatTwoWeb } from '$lib/chat.svelte'
    import { tabPaneState, persistentTabPabeStateKey, connection, requestError, isMobileLayout } from "$lib/shared.svelte";
    import { t } from "$lib/i18n";
    import { addGfdStylesheet } from "$lib/gfd";
    import DynamicTextArea from "../../components/DynamicTextArea.svelte";
    import ChannelSelector from "../../components/ChannelSelector.svelte";
    import TabPane from "../../components/TabPane.svelte";
    import TabPaneOpener from "../../components/TabPaneOpener.svelte";

    let data: App.Warning = $state({ hasWarning: false, content: '' });
    $effect.pre(() => {
        if (page.url.searchParams.has('message')) {
            data = {
                hasWarning: true,
                content: page.url.searchParams.get('message') ?? '',
            };
        } else {
            data = {
                hasWarning: false,
                content: '',
            };
        }
    });

    onMount(() => {
        console.log('the component has mounted');

        // Populate the stylesheet with gfd data
        addGfdStylesheet('/files/gfdata.gfd', '/files/fonticon_ps5.tex');

        // read saved tab pane state from localStorage
        try {
            const tabPaneVisible = window.localStorage.getItem(persistentTabPabeStateKey);
            if (tabPaneVisible !== null) {
                tabPaneState.visible = JSON.parse(tabPaneVisible);
            } else if (isMobileLayout()) {
                // First visit on a phone: the list would cover the whole chat.
                tabPaneState.visible = false;
            }
        } catch (e) {
            // JSON.parse() failed, let's reset what's in localStorage
            window.localStorage.removeItem(persistentTabPabeStateKey);
        }

        // Load all web functions in the background
        const _ = new ChatTwoWeb();
    });
</script>

<svelte:head>
    <title>Chat 2</title>
</svelte:head>

<main class="chat">
    <TabPane />

    <div class="main-content">
        <TabPaneOpener />

        {#if connection.state !== 'open'}
            <div class="connection-status" role="status">
                {connection.state === 'retrying' ? t('reconnecting') : t('connecting')}
            </div>
        {/if}

        <section id="messages">
            <div class="scroll-container">
                <ol id="messages-list"></ol>
            </div>

            <div id="more-messages-indicator">
                <!-- "arrow-down" icon from https://github.com/feathericons/feather, under MIT license -->
                <svg xmlns="http://www.w3.org/2000/svg" width="50" height="50" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="12" y1="5" x2="12" y2="19"/><polyline points="19 12 12 19 5 12"/></svg>
            </div>
        </section>

        {#if data?.hasWarning || requestError.message }
            <section id="warnings">
                {#if data?.hasWarning }
                    <Alert content={data.content} color="warning" dismissible={true}/>
                {/if}
                {#if requestError.message }
                    {#key requestError.seq}
                        <Alert color="warning" dismissible={true}>{requestError.message}</Alert>
                    {/key}
                {/if}
            </section>
        {/if}

        <section id="input">
            <form>
                <div class="input-container">
                    <DynamicTextArea />
                    <ChannelSelector />
                </div>

                <button type="submit" aria-label={t('send')}>{t('send')}</button>
            </form>
        </section>
    </div>
</main>

<div id="timestamp-width-probe"></div>

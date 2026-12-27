<script lang="ts">
    import { selectedTab, knownTabs, tabPaneState, tabPaneAnimationState, closeTabPane, messagesList, scrollMessagesToBottom, isMobileLayout } from "$lib/shared.svelte";
    import { postJson } from "$lib/chat.svelte";
    import { t } from "$lib/i18n";

    async function selectTab(index: number) {
        // On a phone the list covers the chat; picking a tab means the user wants to read it.
        if (isMobileLayout())
            handleClose();

        await postJson('/tab', { index });
    }

    function handleClose() {
        tabPaneAnimationState.noAnimation = false;
        closeTabPane();
    }

    let scrolledToBottom = true;
    function ontransitionstart() {
        scrolledToBottom = messagesList.scrolledToBottom;
    }

    function ontransitionend() {
        if (scrolledToBottom) {
            scrollMessagesToBottom();
        }
    }
</script>

<aside
    id="tabs"
    class:no-animation={tabPaneAnimationState.noAnimation}
    class:hidden={!tabPaneState.visible}
    {ontransitionstart}
    {ontransitionend}
>
    <div class="inner">
        <header>
            <span>{t('tabs')}</span>
            <button type="button" aria-label={t('closeTabs')} title={t('closeTabs')} onclick={() => handleClose()}>
                <!-- "chevron-left" icon from https://github.com/feathericons/feather, under MIT license -->
                <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="15 18 9 12 15 6"/></svg>
            </button>
        </header>

        <hr>

        <ol id="tabs-list">
            {#each knownTabs as tab}
                <li class:active={selectedTab.index === tab.index}>
                    <button type="button" onclick={() => selectTab(tab.index)}>
                        { tab.name } {tab.unreadCount > 0 ? `(${tab.unreadCount})`: '' }
                    </button>
                </li>
            {/each}
        </ol>
    </div>
</aside>

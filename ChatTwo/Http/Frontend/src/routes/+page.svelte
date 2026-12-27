<script lang="ts">
    import { page } from '$app/state'
    import { Alert } from '@sveltestrap/sveltestrap';
    import { t } from '$lib/i18n';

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
</script>

<svelte:head>
    <title>{t('loginTitle')}</title>
</svelte:head>

<main class="auth">
    <h1>{t('loginTitle')}</h1>
    {#if data?.hasWarning }
        <Alert content={data.content} color="warning" dismissible={true}/>
    {/if}
    <form action="/auth" method="POST">
        <label>
            <span class="visually-hidden">{t('authCodeLabel')}</span>
            <input type="password" name="authcode" inputmode="numeric" autocomplete="current-password" placeholder={t('authCodeLabel')}>
        </label>
        <button type="submit" class="submitButton">{t('login')}</button>
    </form>
    <p class="auth-hint">{t('authCodeHint')}</p>
    <!-- The emote only exists when emotes are enabled in the plugin; hide the broken image otherwise. -->
    <div data-sveltekit-preload-data="false">
        <img src="/emote/Sure" alt="" data-sveltekit-preload-data="off" onerror={(e) => (e.currentTarget as HTMLImageElement).style.display = 'none'}>
    </div>
</main>
<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import DnsSheet from './DnsSheet.svelte';
	import { CHANNEL_NAMES, extras, reviewYear } from './extras.svelte.ts';
	import HaSheet from './HaSheet.svelte';
	import NotifySheet from './NotifySheet.svelte';

	// Cells in the account sheet's admin section, and the sheets they open.
	$effect(() => {
		if (ui.accountOpen) extras.loadSummary();
	});

	const channels = $derived.by(() => {
		const n = extras.notify;
		if (!n) return '';
		const on = [n.ntfy.enabled && 'ntfy', n.discord.enabled && 'discord', n.telegram.enabled && 'telegram'].filter(Boolean) as string[];
		return on.length ? on.map((c) => CHANNEL_NAMES[c]).join(', ') : t('extras.notifyOff');
	});
	const haLine = $derived.by(() => {
		const h = extras.ha;
		if (!h) return '';
		if (!h.enabled) return t('extras.haOff');
		return h.status.status === 'connected' ? t('extras.h.status.connected') : h.status.status === 'error' ? t('extras.h.status.error') : t('extras.h.status.connecting');
	});
</script>

<button class="cell" style:--inset="58px" onclick={() => (extras.notifyOpen = true)}>
	<span class="tile-icon" style:background="var(--tile-red)"><Glyph name="bell" size={18} weight={2.2} /></span>
	<span class="grow">
		<span class="b">{t('extras.notify')}</span>
		{#if channels}<span class="b t-foot t-2">{channels}</span>{/if}
	</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
<button class="cell" style:--inset="58px" onclick={() => (extras.haOpen = true)}>
	<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="home" size={18} weight={2.2} /></span>
	<span class="grow">
		<span class="b">{t('extras.ha')}</span>
		{#if haLine}<span class="b t-foot" class:t-2={extras.ha?.status.status !== 'error'} class:warn-text={extras.ha?.status.status === 'error'}>{haLine}</span>{/if}
	</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
<button class="cell" style:--inset="58px" onclick={() => (extras.dnsOpen = true)}>
	<span class="tile-icon" style:background="var(--tile-green)"><Glyph name="globe" size={18} weight={2.2} /></span>
	<span class="grow">
		<span class="b">{t('extras.dns')}</span>
		<span class="b t-foot t-2">{t('extras.dnsSub')}</span>
	</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
<button class="cell" style:--inset="58px" onclick={() => (extras.reviewOpen = true)}>
	<span class="tile-icon" style:background="var(--tile-violet)"><Glyph name="sparkle" size={18} weight={2.2} /></span>
	<span class="grow">
		<span class="b">{t('extras.review', { year: reviewYear() })}</span>
		<span class="b t-foot t-2">{t('extras.reviewSub')}</span>
	</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>

<NotifySheet />
<HaSheet />
<DnsSheet />

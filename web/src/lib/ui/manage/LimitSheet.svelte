<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes, parseDecimal } from '#lib/format.ts';
	import Field from '../Field.svelte';
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { manage } from './manage.svelte.ts';

	// How much the cache may hold. Automatic: the disk minus 5 % headroom. Fixed: a size in GB, never
	// more than the disk allows. Going below what is stored makes room right away, oldest unused first.
	const st = $derived(manage.settings);
	let mode = $state<'auto' | 'fixed'>('auto');
	let gb = $state('');
	let busy = $state(false);

	// starts from the current setting each time the sheet opens
	$effect(() => {
		if (!manage.limitOpen) return;
		untrack(() => {
			const s = manage.settings;
			mode = s && s.limit_override > 0 ? 'fixed' : 'auto';
			const start = s ? s.limit_override || s.env_limit || s.limit_bytes : 0;
			gb = start ? (Math.round(start / 1e8) / 10).toLocaleString(i18n.locale, { useGrouping: false }) : '';
		});
	});

	const value = $derived(parseDecimal(gb) * 1e9);
	const valid = $derived(mode === 'auto' || (Number.isFinite(value) && value >= 1e9));
	const effective = $derived(st ? (mode === 'auto' ? (st.env_limit > 0 ? Math.min(st.env_limit, st.disk_limit) : st.disk_limit) : Math.min(value, st.disk_limit)) : 0);
	const evicts = $derived(st && valid ? Math.max(0, st.used_bytes - effective * 0.97) : 0);
	const error = $derived(mode === 'fixed' && gb && !valid ? t('manage.limitTooSmall') : '');

	async function save() {
		if (!valid || busy) return;
		busy = true;
		try {
			await manage.setLimit(mode === 'auto' ? 0 : Math.round(value));
			ui.say(t('toast.saved'));
			manage.limitOpen = false;
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}
</script>

<Sheet bind:open={manage.limitOpen} label={t('manage.limit')}>
	{#snippet header()}
		<SheetBar
			title={t('manage.limit')}
			leading={{ label: t('common.cancel'), run: () => (manage.limitOpen = false) }}
			confirm={{ label: t('common.save'), run: save, disabled: !valid || busy }}
		/>
	{/snippet}
	<div class="wrap">
		{#if st}
			<div class="section">
				<div class="group pad">
					<Segmented
						bind:value={mode}
						label={t('manage.limit')}
						options={[
							{ value: 'auto', label: t('manage.limitModeAuto') },
							{ value: 'fixed', label: t('manage.limitModeFixed') }
						]}
					/>
				</div>
				<p class="section-foot">
					{#if mode === 'auto'}
						{st.env_limit > 0 ? t('manage.limitAutoEnv', { size: bytes(st.env_limit) }) : t('manage.limitAutoText', { size: bytes(st.disk_limit) })}
					{:else}
						{t('manage.limitFixedText', { max: bytes(st.disk_limit) })}
					{/if}
				</p>
			</div>

			{#if mode === 'fixed'}
				<div class="section">
					<Field label={t('manage.limitGb')} bind:value={gb} {error} hint={valid && value > st.disk_limit ? t('manage.limitCapped', { size: bytes(st.disk_limit) }) : ''} />
				</div>
			{/if}

			<div class="section">
				<div class="group">
					<div class="cell"><span class="grow">{t('manage.stored')}</span><span class="value">{bytes(st.used_bytes)}</span></div>
					<div class="cell"><span class="grow">{t('manage.limitThen')}</span><span class="value">{valid ? bytes(effective) : '–'}</span></div>
				</div>
				{#if evicts > 0}
					<p class="section-foot warn">{t('manage.limitEvicts', { size: bytes(evicts) })}</p>
				{/if}
			</div>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 8px 0 calc(var(--safe-bottom) + 40px);
	}
	.pad {
		padding: 10px;
	}
	.section :global(.fld) {
		padding: 0 4px;
	}
</style>

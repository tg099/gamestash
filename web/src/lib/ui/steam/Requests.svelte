<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes } from '#lib/format.ts';
	import { ui } from '../ui.svelte.ts';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { gb, gbText, steamSettings } from './settings.svelte.ts';

	// Settings page, admins: what people without admin rights may ask for, and how much of the cache
	// their wishes may take.
	const s = $derived(steamSettings.s);
	const people = $derived(s?.users.filter((u) => !u.is_admin) ?? []);

	let defaultQuota = $state('');
	let quotaInput = $state<Record<number, string>>({});
	// filled when the settings are loaded, not each time one of them is saved (that would wipe what is being typed)
	const loaded = $derived(steamSettings.s);
	$effect(() => {
		const v = loaded;
		if (!v) return;
		untrack(() => {
			defaultQuota = gbText(v.defaults.default_quota);
			quotaInput = Object.fromEntries(v.users.map((u) => [u.id, u.quota === null ? '' : gbText(u.quota) || '0']));
		});
	});

	function saveDefault() {
		const v = gb(defaultQuota) ?? 0;
		if (Number.isNaN(v)) {
			defaultQuota = gbText(s?.defaults.default_quota);
			return ui.say(t('steam.set.quotaInvalid'), 'alert', 'fault');
		}
		if (s && v !== s.defaults.default_quota) steamSettings.save({ default_quota: v });
	}
	function saveOne(id: number) {
		const v = gb(quotaInput[id] ?? '');
		const before = s?.users.find((u) => u.id === id)?.quota ?? null;
		if (v !== null && Number.isNaN(v)) {
			quotaInput[id] = before === null ? '' : gbText(before) || '0';
			return ui.say(t('steam.set.quotaInvalid'), 'alert', 'fault');
		}
		if (v === before) return;
		steamSettings.saveQuota(id, v);
	}
</script>

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.requests')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow"><span class="b">{t('steam.set.autoApprove')}</span><span class="b t-foot t-2">{t('steam.set.autoApproveText')}</span></span>
				<Switch bind:checked={() => s.defaults.auto_approve, (v) => steamSettings.save({ auto_approve: v })} label={t('steam.set.autoApprove')} />
			</div>
			<label class="cell">
				<span class="grow">{t('steam.set.defaultQuota')}</span>
				<input class="in num" inputmode="decimal" bind:value={defaultQuota} onblur={saveDefault} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} placeholder={t('steam.set.noLimit')} aria-label={t('steam.set.defaultQuota')} />
				<span class="unit">GB</span>
			</label>
		</div>
	</section>

	{#if people.length}
		<section class="section">
			<div class="section-head"><span class="caps">{t('steam.set.quotas')}</span></div>
			<ul class="group">
				{#each people as u (u.id)}
					<li>
						<label class="cell">
							<span class="grow">
								<span class="b clip">{u.display_name}</span>
								<span class="b t-foot t-2">{t('steam.set.used', { used: bytes(u.used) })}</span>
							</span>
							<input class="in num" inputmode="decimal" bind:value={quotaInput[u.id]} onblur={() => saveOne(u.id)} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} placeholder={t('steam.set.asDefault')} aria-label={t('steam.set.quotaFor', { name: u.display_name })} />
							<span class="unit">GB</span>
						</label>
					</li>
				{/each}
			</ul>
			<p class="section-foot">{t('steam.set.quotasFoot')}</p>
		</section>
	{/if}
{/if}

<style>
	.num {
		flex: 0 0 6.5em;
		text-align: right;
		font-variant-numeric: tabular-nums;
	}
	.unit {
		color: var(--label-2);
	}
</style>

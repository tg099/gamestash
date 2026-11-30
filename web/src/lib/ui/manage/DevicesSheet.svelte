<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { manage, type Device } from './manage.svelte.ts';

	// The PCs that downloaded through the cache, by address, with what each got from where. Admins
	// give them names, so "192.168.1.23" becomes "Tristans PC".
	$effect(() => {
		if (manage.devicesOpen) untrack(() => manage.loadDevices().catch(ui.fail));
	});

	async function save(d: Device, el: HTMLInputElement) {
		const name = el.value.trim();
		if (name === (d.name ?? '')) return;
		try {
			await manage.rename(d.ip, name);
			ui.say(t('toast.saved'));
		} catch (e) {
			el.value = d.name ?? '';
			ui.fail(e);
		}
	}
</script>

<Sheet bind:open={manage.devicesOpen} label={t('manage.devices')}>
	{#snippet header()}
		<SheetBar title={t('manage.devices')} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (manage.devicesOpen = false) }} />
	{/snippet}
	<div class="wrap">
		<div class="section">
			{#if manage.devices.length}
				<ul class="group">
					{#each manage.devices as d (d.ip)}
						<li>
							<div class="cell dev" style:--inset="60px">
								<span class="tile-icon" style:background={d.name ? 'var(--tile-blue)' : 'var(--tile-grey)'}><Glyph name="monitor" size={18} weight={2.2} /></span>
								<span class="grow">
									<input
										class="in name"
										value={d.name ?? ''}
										placeholder={t('manage.devicePh')}
										maxlength="60"
										aria-label={t('manage.deviceName', { ip: d.ip })}
										onblur={(e) => save(d, e.currentTarget)}
										onkeydown={(e) => e.key === 'Enter' && e.currentTarget.blur()}
									/>
									<span class="b t-foot t-2"><span class="mono">{d.ip}</span> · {t('manage.deviceBytes', { hit: bytes(d.hit_bytes), miss: bytes(d.miss_bytes) })} · {ago(d.last_seen)}</span>
								</span>
							</div>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('manage.devicesFoot')}</p>
			{:else}
				<div class="group"><p class="cell t-2">{t('manage.devicesEmpty')}</p></div>
			{/if}
		</div>
	</div>
</Sheet>

<style>
	.wrap {
		padding: 8px 0 calc(var(--safe-bottom) + 40px);
	}
	.dev {
		padding-top: 10px;
		padding-bottom: 10px;
	}
	.name {
		display: block;
		width: 100%;
		font-weight: 500;
	}
	.name:focus {
		box-shadow: 0 1.5px 0 var(--accent);
	}
	.mono {
		font-size: 0.95em;
	}
</style>

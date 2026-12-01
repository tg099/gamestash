<script lang="ts">
	import { steady } from '../steady.ts';
	import { bytes, num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import { errorText, t, type Key } from '../i18n.svelte.ts';
	import { reverse, type Result } from './reverse.svelte.ts';

	// A run of the Rückwärts-Import: the game being taken over, how far, and how the finished ones went.
	// The same in the sheets and on the Downloads tab, where it can be watched while the sheet is closed.
	let { results = true, title, onclear }: { results?: boolean; title?: string; onclear?: () => void } = $props();

	const c = $derived(reverse.current);

	function line(r: Result): string {
		if (r.error) return r.error === 'lost' ? t('rev.lib.lost') : errorText(r.error);
		if (r.nothing) return t('rev.nothing');
		if (r.files && !r.found) return t('rev.lib.noFiles');
		const parts = [t('rev.lib.taken', { size: bytes(r.taken) })];
		if (r.mismatch) parts.push(t('rev.lib.mismatch', { n: num(r.mismatch) }));
		if (r.noRoom) parts.push(t('rev.lib.noRoom', { n: num(r.noRoom) }));
		return parts.join(' · ');
	}
	const bad = (r: Result) => !!r.error || (!r.nothing && r.files > 0 && !r.found);
</script>

{#if c || (results && reverse.results.length)}
	<div class="section">
		{#if title}
			<div class="section-head">
				<h2>{title}</h2>
				{#if onclear && !c}<button class="gbtn glass lq" onclick={onclear}>{t('prefill.done.clear')}</button>{/if}
			</div>
		{/if}
		<div class="stack">
			{#if c}
				<div class="group pad">
					{#if c.count > 1}<p class="t-foot t-2">{t('rev.lib.step', { i: num(c.index + 1), n: num(c.count) })}</p>{/if}
					<div class="top">
						<p class="strong clip">{c.name}</p>
						<button class="text-btn" onclick={() => reverse.stop()}>{t('rev.stop')}</button>
					</div>
					<div class="meter" role="progressbar" aria-label={c.name} aria-valuemin="0" aria-valuemax="1" aria-valuenow={reverse.share}><span style:width="{reverse.share * 100}%"></span></div>
					<p class="t-foot t-2 live" use:steady>
						{#if c.step === 'prepare'}{t('rev.preparing')}{:else}{t('rev.lib.sending', { done: num(c.sent), total: num(c.total) })}{/if}
						{#if c.need}· {t('rev.lib.need', { size: bytes(c.needBytes) })}{/if}
					</p>
				</div>
			{:else if reverse.finished && reverse.results.length > 1}
				<div class="group pad"><p class="strong">{t('rev.lib.done', { n: num(reverse.results.length), size: bytes(reverse.taken) })}</p></div>

			{/if}
			{#if results && reverse.results.length}
				<ul class="group">
					{#each reverse.results as r, i (i)}
						<li>
							<div class="cell" style:--inset="56px">
								<span class="tile-icon" style:background={bad(r) ? 'var(--tile-red)' : 'var(--tile-green)'}>
									<Glyph name={bad(r) ? 'alert' : 'check'} size={16} weight={2.6} />
								</span>
								<span class="grow">
									<span class="b clip">{r.name}</span>
									<span class="b t-foot t-2">{line(r)}</span>
									{#each r.problems as p, k (k)}<span class="b t-foot warn-text">{t(`rev.problem.${p}` as Key)}</span>{/each}
								</span>
							</div>
						</li>
					{/each}
				</ul>
			{/if}
		</div>
		{#if c}<p class="section-foot">{t('rev.lib.keepOpen')}</p>{:else if reverse.finished && reverse.results.some((r) => r.done > 0)}<p class="section-foot">{t('rev.lib.off')}</p>{/if}
	</div>
{/if}

<style>
	/* numbers that run: digits of one width (and use:steady), so the row keeps its height */
	.live {
		font-variant-numeric: tabular-nums;
	}
	.stack {
		display: grid;
		gap: 16px;
	}
	.pad {
		display: grid;
		gap: 8px;
		padding: 16px 20px;
	}
	.top {
		display: flex;
		align-items: center;
		gap: 12px;
	}
	.top .strong {
		flex: 1;
		min-width: 0;
	}
	.strong {
		font-weight: 500;
	}
	.meter {
		height: 8px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
		transition: width 0.4s ease;
	}
	.t-foot {
		font-variant-numeric: tabular-nums;
	}
	@media (prefers-reduced-motion: reduce) {
		.meter span {
			transition: none;
		}
	}
</style>

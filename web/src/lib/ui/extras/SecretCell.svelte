<script lang="ts" module>
	/** what the server gets: null keeps the stored secret, '' removes it, anything else replaces it */
	export const secretOut = (value: string, cleared: boolean) => (cleared ? '' : value.trim() ? value.trim() : null);
</script>

<script lang="ts">
	import { t } from '../i18n.svelte.ts';

	// A secret in a form cell: never shown, only that one is stored ("Saved (••••3f9a)"). Typing replaces it.
	let {
		label,
		mask,
		value = $bindable(''),
		cleared = $bindable(false),
		placeholder = ''
	}: { label: string; mask: string | null; value?: string; cleared?: boolean; placeholder?: string } = $props();
	const id = `s${Math.random().toString(36).slice(2, 8)}`;
</script>

<div class="cell">
	<label class="lbl" for={id}>{label}</label>
	<input
		{id}
		class="in mono"
		type="password"
		bind:value
		oninput={() => (cleared = false)}
		placeholder={cleared ? t('extras.secretRemoved') : mask ? t('extras.secretKept', { mask }) : placeholder}
		autocomplete="new-password"
		spellcheck="false"
		autocapitalize="off"
	/>
	{#if mask && !value && !cleared}
		<button type="button" class="rm" onclick={() => (cleared = true)}>{t('extras.secretRemove')}</button>
	{/if}
</div>

<style>
	.rm {
		flex: none;
		color: var(--red-text);
		font-size: var(--f-sub);
		font-weight: 500;
		min-height: 32px;
	}
	.in.mono::placeholder {
		font-family: system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif;
		letter-spacing: 0;
	}
</style>

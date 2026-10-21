<script lang="ts">
  import { fade, fly, scale } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import Logo from '../../lib/components/Logo.svelte'
  import { inView, play, reducedMotion, wait } from '../motion'
  import { userOs } from '../downloads.svelte'
  import Icon from './Icon.svelte'

  // Setting the desktop app up: tray (menu bar) icon → Settings → a knowledge file on this computer, or a SixthSense
  // account (signed in through the browser, which hands the app its own API key).
  type Mode = 'account' | 'local'

  const os = userOs === 'mac' ? 'mac' : 'windows'
  const TEXT = os === 'mac'
    ? { local: 'This Mac (a knowledge file)', remote: 'A SixthSense server', file: '~/Library/Application Support/SixthSense/knowledge.db', save: 'Apply', place: 'Finder' }
    : { local: 'This computer (a knowledge file)', remote: 'A SixthSense server (6thsen.se or self-hosted)', file: 'C:\\Users\\you\\AppData\\Roaming\\SixthSense\\knowledge.db', save: 'Save', place: 'Explorer' }
  const MENU = os === 'mac'
    ? ['Open SixthSense Folder', 'Open Web App', 'Pause Syncing', 'Settings…', 'Quit SixthSense']
    : ['Open SixthSense folder', 'Open web app', 'Pause syncing', 'Settings…', 'View log', 'Quit']
  const SETTINGS = MENU.findIndex(m => m.startsWith('Settings'))

  let mode = $state<Mode>('account')
  let menu = $state(false)
  let menuStatus = $state('Not signed in')
  let settings = $state(false)
  let choice = $state<Mode>('local')
  let account = $state('Not signed in.')
  let browser = $state<'none' | 'ask' | 'done'>('none')
  let done = $state('')
  let press = $state('')
  let active = $state(false)
  let manual = $state(false)

  function finished(m: Mode) {
    mode = m
    menu = false; settings = true; choice = m; browser = 'none'; press = ''
    account = m === 'account' ? 'Signed in.' : 'Not signed in.'
    done = m === 'account' ? 'Signed in · up to date' : 'Local server running · up to date'
  }
  if (reducedMotion) finished('account')

  /** Shows a click on a control. */
  async function click(target: string, signal: AbortSignal) {
    press = target
    await wait(420, signal)
    press = ''
  }

  async function run(m: Mode, signal: AbortSignal) {
    mode = m
    menu = false; settings = false; choice = 'local'; account = 'Not signed in.'; browser = 'none'; done = ''; press = ''
    menuStatus = m === 'account' ? 'Not signed in' : 'Starting…'
    await wait(700, signal)
    menu = true
    await wait(1100, signal)
    await click('menu-settings', signal)
    menu = false
    settings = true
    await wait(900, signal)
    if (m === 'account') {
      await click('remote', signal)
      choice = 'account'
      await wait(700, signal)
      await click('signin', signal)
      account = 'Waiting for the browser… confirm there to connect this computer.'
      await wait(800, signal)
      browser = 'ask'
      await wait(2600, signal)
      await click('connect', signal)
      browser = 'done'
      await wait(1300, signal)
      browser = 'none'
      account = 'Signed in.'
      await wait(900, signal)
    } else {
      await click('local', signal)
      choice = 'local'
      await wait(1400, signal)
    }
    await click('save', signal)
    done = m === 'account' ? 'Signed in · up to date' : 'Local server running · up to date'
    await wait(3600, signal)
  }

  async function scene(signal: AbortSignal) {
    for (const m of ['account', 'local'] as Mode[]) await run(m, signal)
  }

  let userRun: AbortController | null = null
  function choose(m: Mode) {
    manual = true
    userRun?.abort()
    if (reducedMotion) return finished(m)
    userRun = new AbortController()
    run(m, userRun.signal).then(() => finished(m)).catch(() => {})
  }

  $effect(() => { if (active && !manual && !reducedMotion) return play(scene) })
</script>

<div class="stage {os}" {@attach inView(v => (active = v))}>
  <div class="bar">
    <div class="seg" role="group" aria-label="Sync with">
      <button class:active={mode === 'account'} aria-pressed={mode === 'account'} onclick={() => choose('account')}>Your account</button>
      <button class:active={mode === 'local'} aria-pressed={mode === 'local'} onclick={() => choose('local')}>Only this computer</button>
    </div>
  </div>

  <div class="desk">
    {#if settings}
      <div class="settings" in:scale={{ start: 0.96, duration: 300, easing: cubicOut }} out:fade={{ duration: 200 }}>
        <header><strong>{os === 'mac' ? 'Settings' : 'SixthSense settings'}</strong></header>
        <div class="form">
          <span class="label">Sync with</span>
          <div class="option" class:press={press === 'local'}>
            <span class="radio" class:on={choice === 'local'}></span>{TEXT.local}
          </div>
          {#if choice === 'local'}
            <div class="field" in:fade={{ duration: 200 }}><span class="path">{TEXT.file}</span></div>
          {/if}
          <div class="option" class:press={press === 'remote'}>
            <span class="radio" class:on={choice === 'account'}></span>{TEXT.remote}
          </div>
          {#if choice === 'account'}
            <div class="field row" in:fade={{ duration: 200 }}>
              <span class="path">https://6thsen.se</span>
              <span class="btn" class:press={press === 'signin'}>Sign in…</span>
            </div>
            {#key account}<p class="account muted" in:fade={{ duration: 200 }}>{account}</p>{/key}
          {/if}
          <div class="actions">
            {#if os === 'windows'}<span class="btn">Cancel</span>{/if}
            <span class="btn primary" class:press={press === 'save'}>{TEXT.save}</span>
          </div>
        </div>
      </div>
    {/if}

    {#if browser !== 'none'}
      <div class="browser" in:fly={{ x: 40, duration: 500, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <div class="url"><span class="lock" aria-hidden="true"></span>6thsen.se</div>
        {#if browser === 'ask'}
          <div class="dialog">
            <strong>Connect the desktop app?</strong>
            <p>The SixthSense desktop app on <b>{os === 'mac' ? 'your Mac' : 'DESKTOP-4F2K9'}</b> wants access to your knowledge, to show it as a folder in {TEXT.place}. It gets its own API key, which you can revoke under Account.</p>
            <div class="actions"><span class="btn">Cancel</span><span class="btn primary" class:press={press === 'connect'}>Connect</span></div>
          </div>
        {:else}
          <div class="dialog connected" in:fade={{ duration: 250 }}><span class="ok"><Icon name="check" size={22} /></span><strong>Connected</strong><p class="muted">You can close this tab.</p></div>
        {/if}
      </div>
    {/if}

    {#if menu}
      <div class="menu" in:fly={{ y: os === 'mac' ? -8 : 8, duration: 300, easing: cubicOut }} out:fade={{ duration: 180 }}>
        <span class="item status muted">{menuStatus}</span>
        <span class="sep"></span>
        {#each MENU as m, i (m)}
          {#if i === MENU.length - 1}<span class="sep"></span>{/if}
          <span class="item" class:press={i === SETTINGS && press === 'menu-settings'}>{m}</span>
        {/each}
      </div>
    {/if}

    {#if done}
      <div class="toast" in:fly={{ y: os === 'mac' ? -10 : 10, duration: 400, easing: cubicOut }}>
        <Logo size={18} />
        <div><strong>SixthSense</strong><span class="muted">{done}. The folder is in {TEXT.place}.</span></div>
      </div>
    {/if}

    <!-- The notification area (Windows) or the menu bar (Mac), with the app's icon. -->
    <div class="tray" class:lit={menu}>
      <span class="clock muted">{os === 'mac' ? 'Mon 9:41' : '9:41'}</span>
      <span class="tray-icon"><Logo size={16} /></span>
    </div>
  </div>
</div>

<style>
  .stage { position: relative; }
  .bar { display: flex; justify-content: center; margin-bottom: 18px; }
  .seg { padding: 4px; background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); box-shadow: var(--shadow-sm); }
  .seg button { font-size: 13px; padding: 6px 14px; }

  /* A bit of desktop: the window(s) above, the taskbar (Windows) or menu bar (Mac) at the edge. */
  .desk { position: relative; height: 390px; border-radius: 16px; overflow: hidden; background: color-mix(in oklab, var(--panel-2) 70%, var(--bg)); border: 1px solid var(--border); }
  .tray { position: absolute; left: 0; right: 0; display: flex; flex-direction: row-reverse; align-items: center; gap: 12px; height: 34px; padding: 0 14px; background: color-mix(in srgb, var(--panel) 82%, transparent); backdrop-filter: blur(10px); font-size: 12px; }
  .windows .tray { bottom: 0; border-top: 1px solid var(--border); }
  .mac .tray { top: 0; height: 28px; border-bottom: 1px solid var(--border); }
  .tray-icon { display: grid; place-items: center; width: 28px; height: 24px; border-radius: 6px; transition: background .2s; }
  .tray.lit .tray-icon { background: color-mix(in oklab, var(--accent) 18%, transparent); }

  .menu { position: absolute; z-index: 3; right: 10px; width: 216px; padding: 5px; display: flex; flex-direction: column; background: var(--panel); border: 1px solid var(--border); border-radius: 10px; box-shadow: var(--shadow); font-size: 13px; }
  .windows .menu { bottom: 40px; }
  .mac .menu { top: 32px; }
  .item { padding: 5px 10px; border-radius: 6px; white-space: nowrap; }
  .item.status { font-size: 12px; }
  .sep { height: 1px; margin: 4px 6px; background: var(--border); }

  .settings { position: absolute; z-index: 1; left: 50%; top: 50%; translate: -50% -52%; width: min(440px, calc(100% - 24px)); background: var(--panel); border: 1px solid var(--border); border-radius: 12px; box-shadow: var(--shadow); font-size: 13px; overflow: hidden; }
  .mac .settings { top: calc(50% + 14px); }
  .settings header { padding: 10px 16px; border-bottom: 1px solid var(--border); background: var(--panel-2); text-align: center; }
  .windows .settings header { text-align: left; }
  .form { padding: 14px 18px 16px; display: flex; flex-direction: column; gap: 8px; }
  .label { font-weight: 650; }
  .option { display: flex; align-items: center; gap: 9px; padding: 3px 6px; margin: 0 -6px; border-radius: 6px; }
  .radio { width: 14px; height: 14px; flex-shrink: 0; border-radius: 50%; border: 1.5px solid var(--muted); transition: border .2s; }
  .radio.on { border: 4.5px solid var(--accent); }
  .field { margin-left: 23px; display: flex; align-items: center; gap: 8px; }
  .path { flex: 1; min-width: 0; padding: 5px 9px; border: 1px solid var(--border); border-radius: 6px; font-family: var(--mono); font-size: 11.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .account { margin: 0 0 0 23px; font-size: 12px; min-height: 1.4em; }
  .actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 6px; }
  .btn { padding: 5px 14px; border: 1px solid var(--border); border-radius: 7px; background: var(--panel); box-shadow: var(--shadow-sm); font-size: 12.5px; white-space: nowrap; transition: transform .15s, box-shadow .15s; }
  .btn.primary { background: var(--text); color: var(--bg); border-color: var(--text); }
  /* A click: a ring of the accent, briefly pressed in. */
  .press { box-shadow: 0 0 0 3px color-mix(in oklab, var(--accent) 35%, transparent) !important; background: color-mix(in oklab, var(--accent) 12%, var(--panel)); }
  .btn.press { transform: scale(.96); }
  .btn.primary.press { background: var(--text); }

  .browser { position: absolute; z-index: 2; right: 16px; top: 22px; width: min(320px, calc(100% - 32px)); background: var(--panel); border: 1px solid var(--border); border-radius: 12px; box-shadow: var(--shadow); overflow: hidden; font-size: 13px; }
  .mac .browser { top: 42px; }
  .url { display: flex; align-items: center; gap: 7px; margin: 8px; padding: 5px 10px; border-radius: var(--pill); background: var(--panel-2); font-size: 12px; color: var(--muted); }
  .lock { width: 8px; height: 7px; border-radius: 1.5px; background: currentColor; position: relative; top: 1px; }
  .lock::before { content: ''; position: absolute; left: 1.5px; top: -4px; width: 5px; height: 5px; border: 1.3px solid currentColor; border-bottom: none; border-radius: 3px 3px 0 0; box-sizing: border-box; }
  .dialog { padding: 6px 16px 14px; display: flex; flex-direction: column; gap: 8px; }
  .dialog p { margin: 0; line-height: 1.5; font-size: 12.5px; }
  .connected { align-items: center; text-align: center; padding: 18px 16px 22px; gap: 6px; }
  .ok { color: var(--accent); }

  .toast { position: absolute; z-index: 3; right: 12px; display: flex; align-items: center; gap: 12px; width: min(330px, calc(100% - 24px)); padding: 11px 14px; background: var(--panel); border: 1px solid var(--border); border-radius: 12px; box-shadow: var(--shadow); font-size: 12.5px; }
  .windows .toast { bottom: 44px; }
  .mac .toast { top: 38px; }
  .toast div { display: flex; flex-direction: column; gap: 1px; }

  @media (max-width: 760px) {
    .seg button { font-size: 12px; padding: 5px 10px; }
    .desk { height: 420px; }
    .browser { right: 8px; left: 8px; width: auto; }
  }
</style>

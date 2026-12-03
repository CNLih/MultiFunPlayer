import type { MfpApiClient, RouteSegmentRequest, RouteSegmentStatus } from './api';
import { t } from './locales';
import type { AppState, MediaSource, RuntimeSourceRoute, StatusResponse } from './store';

interface Entry {
  id: string;
  binding: string;
  open: boolean;
  busy: boolean;
  status?: RouteSegmentStatus;
  unreachable?: boolean;
  reading?: AbortController;
}

export function createRouteSegmentControls(root: HTMLElement, api: MfpApiClient,
  getState: () => AppState, reportError: (message: string) => void,
  clockStatus: (status: StatusResponse) => void) {
  const entries = new Map<string, Entry>();
  let timer: number | undefined;
  let clockBusy = false;
  const forms = () => root.querySelectorAll<HTMLFormElement>('[data-route-segment-form]');
  const bindingKey = (route?: RuntimeSourceRoute) => JSON.stringify(route
    ? [route.scriptId, route.scriptMatchMode, route.detachedScriptAxes] : null);
  const kindOf = (source: MediaSource) => source.kind.toLowerCase();
  const visibleFor = (state: AppState, source: MediaSource) => state.mode === 'server' && (kindOf(source) === 'internal'
    ? state.internalSegmentSupported : ['jellyfin', 'emby'].includes(kindOf(source)) && state.observedHttpSegmentSupported);

  function render(state: AppState, source: MediaSource): string {
    if (!visibleFor(state, source)) return '';
    return `<details class="route-navigation route-segment" data-route-segment ${entries.get(source.id)?.open ? 'open' : ''}>
      <summary>${t('routeSegment.title')}</summary>
      <form data-route-segment-form>
        <p role="status" data-segment-status>${t('routeSegment.loading')}</p>
        <p data-segment-unavailable hidden>${t('routeSegment.unavailable')}</p>
        ${kindOf(source) === 'internal' ? `<div class="segment-clock-controls">
          <button type="submit" class="button button-secondary" value="load-clock" data-segment-clock formnovalidate disabled hidden>${t('routeSegment.loadClock')}</button>
          <button type="submit" class="button button-secondary" value="toggle-clock" data-segment-clock formnovalidate disabled hidden>${t('routeSegment.playClock')}</button>
        </div>` : ''}
        <fieldset>
          <label>${t('routeSegment.start')}<input type="number" name="start" min="0" step="any" required /></label>
          <label>${t('routeSegment.end')}<input type="number" name="end" min="0" step="any" required /></label>
          <button type="submit" class="button button-secondary" value="range" data-segment-action disabled>${t('routeSegment.apply')}</button>
          <button type="submit" class="button button-secondary" value="chapter" data-segment-action formnovalidate disabled>${t('routeSegment.chapter')}</button>
          <button type="submit" class="button button-secondary" value="clear" data-segment-action formnovalidate disabled>${t('routeSegment.clear')}</button>
        </fieldset>
      </form></details>`;
  }

  function context(form: HTMLFormElement, state = getState()) {
    // Read the stable ID from the enclosing route card; media ordering can change between renders.
    const id = form.closest<HTMLElement>('[data-runtime-playback]')?.dataset.runtimePlayback;
    const source = state.media.find(s => s.id === id);
    const route = state.runtimeRoutes.find(r => r.sourceId === id);
    return source && route && visibleFor(state, source) ? { source, route } : undefined;
  }

  function controls(state: AppState, source: MediaSource, route: RuntimeSourceRoute, entry: Entry) {
    const internal = kindOf(source) === 'internal';
    const duration = (internal ? state.internalClockDurationSeconds : source.mediaState?.durationSeconds) ?? 0;
    const outputs = internal ? state.runtimeRoutes.filter(r => state.media.some(m => m.id === r.sourceId
      && m.status === 'online' && kindOf(m) === 'internal')).flatMap(r => r.scriptId ? r.outputIds : []) : route.outputIds;
    const connected = state.outputs.filter(out => outputs.includes(out.id) && out.status === 'online');
    const polled = connected.some(out => out.updateType?.toLowerCase() === 'polledupdate');
    const status = entry.status;
    const foreignOwner = Boolean(status?.active && status.ownerSourceId
      && status.ownerSourceId.toLowerCase() !== source.id.toLowerCase());
    const usable = source.status === 'online' && duration > 0 && !polled
      && (internal ? !!route.scriptId || route.scriptMatchMode === 'global' : !!route.scriptId && connected.length > 0 && source.controls.canSeek);
    const canEdit = usable && !foreignOwner && !entry.busy && (!internal || !clockBusy) && status !== undefined && !entry.unreachable;
    return { duration, usable, foreignOwner, range: canEdit && status.phase !== 'dispatching',
      chapter: canEdit && !!route.scriptId && status.phase !== 'dispatching',
      clear: status?.active === true && !foreignOwner && !entry.busy && (!internal || source.status === 'online') };
  }

  function paint(form: HTMLFormElement, state: AppState, source: MediaSource, route: RuntimeSourceRoute, entry: Entry) {
    const view = controls(state, source, route, entry);
    const unavailable = form.querySelector<HTMLElement>('[data-segment-unavailable]')!;
    unavailable.hidden = view.usable;
    for (const action of ['range', 'chapter', 'clear'] as const) {
      const button = form.querySelector<HTMLButtonElement>(`[data-segment-action][value="${action}"]`)!;
      button.disabled = !view[action];
    }
    for (const button of form.querySelectorAll<HTMLButtonElement>('[data-segment-clock]')) {
      const connected = source.status === 'online';
      const loaded = state.internalNavigationClockLoaded === true;
      button.hidden = button.value === 'load-clock' ? loaded || !route.scriptId : !loaded;
      button.disabled = clockBusy || !connected || entry.busy;
      if (button.value === 'toggle-clock') {
        const text = t(state.playing ? 'routeSegment.pauseClock' : 'routeSegment.playClock');
        if (button.textContent !== text) button.textContent = text;
      }
    }
    for (const input of form.querySelectorAll<HTMLInputElement>('input[type="number"]')) {
      input.max = view.duration > 0 ? String(view.duration) : '';
    }
    const status = entry.status;
    const statusLabel = form.querySelector<HTMLElement>('[data-segment-status]')!;
    const seconds = (value: number | null | undefined) => value?.toLocaleString(undefined, { maximumFractionDigits: 6 }) ?? '—';
    const bounds = status?.active ? t('routeSegment.bounds', { start: seconds(status.startSeconds), end: seconds(status.endSeconds) }) : '';
    const message = entry.unreachable ? t('routeSegment.readFailed')
      : !status ? t('routeSegment.loading') : !status.active ? t('routeSegment.inactive')
      : view.foreignOwner ? `${bounds} ${t('routeSegment.owner', { owner: status.ownerSourceId ?? '' })}`
      : `${bounds} ${t(`routeSegment.phase.${status.phase ?? 'internal'}`)}`;
    if (statusLabel.textContent !== message) statusLabel.textContent = message;
  }

  function stopReading(entry: Entry) {
    entry.reading?.abort();
    entry.reading = undefined;
  }

  function update() {
    const state = getState();
    const alive = new Set<string>();
    for (const form of forms()) {
      const current = context(form, state);
      if (!current) continue;
      const { source, route } = current;
      alive.add(source.id);
      const nextBinding = bindingKey(route);
      const entry = entries.get(source.id) ?? { id: source.id, binding: nextBinding, busy: false, open: false };
      entries.set(source.id, entry);
      if (entry.binding !== nextBinding) {
        stopReading(entry);
        entry.binding = nextBinding;
        entry.status = undefined;
        entry.unreachable = false;
        form.reset();
      }
      const open = form.closest('details')?.open === true;
      if (entry.open && !open) stopReading(entry);
      entry.open = open;
      paint(form, state, source, route, entry);
    }
    for (const [id, entry] of entries)
      if (!alive.has(id)) { stopReading(entry); entries.delete(id); }
    const shouldPoll = !document.hidden && [...entries.values()].some(e => e.open);
    if (!shouldPoll && timer !== undefined) { clearInterval(timer); timer = undefined; }
    if (shouldPoll && timer === undefined) {
      timer = window.setInterval(poll, 800);
      poll();
    }
  }

  function poll() {
    if (document.hidden) return;
    for (const entry of entries.values()) {
      if (!entry.open || entry.busy || entry.reading) continue;
      const reading = new AbortController();
      entry.reading = reading;
      const deadline = window.setTimeout(() => reading.abort(), 5000);
      void api.getRouteSegment(entry.id, reading.signal).then(status => {
        if (entry.reading !== reading || reading.signal.aborted) return;
        entry.status = status;
        entry.unreachable = false;
      }).catch(() => {
        if (entry.reading === reading) entry.unreachable = true;
      }).finally(() => {
        clearTimeout(deadline);
        if (entry.reading === reading) { entry.reading = undefined; update(); }
      });
    }
  }

  function onToggle(event: Event) {
    if (!(event.target instanceof HTMLDetailsElement) || !event.target.hasAttribute('data-route-segment')
        || !root.contains(event.target)) return;
    update();
    if (event.target.open) poll();
  }

  async function submit(form: HTMLFormElement, action: string) {
    const state = getState();
    const current = context(form, state);
    if (!current) return;
    const { source, route } = current;
    const entry = entries.get(source.id);
    if (!entry || entry.binding !== bindingKey(route)) return;
    if (action === 'load-clock' || action === 'toggle-clock') {
      if (kindOf(source) !== 'internal' || clockBusy || entry.busy || source.status !== 'online') return;
      const loaded = state.internalNavigationClockLoaded === true;
      if (action === 'load-clock' ? loaded || !route.scriptId : !loaded) return;
      clockBusy = true;
      update();
      try {
        clockStatus(action === 'load-clock' ? await api.loadScript(route.scriptId!)
          : await api.command(state.playing ? 'pause' : 'play'));
      } catch (error) {
        reportError(error instanceof Error ? error.message : t('routeSegment.writeFailed'));
      } finally {
        clockBusy = false;
        update();
      }
      return;
    }
    const buttons = controls(state, source, route, entry);
    if (action !== 'range' && action !== 'chapter' && action !== 'clear') return;
    if (!buttons[action]) return;
    let request: RouteSegmentRequest | undefined;
    if (action === 'chapter') request = { currentChapter: true };
    if (action === 'range') {
      const startSeconds = Number((form.elements.namedItem('start') as HTMLInputElement).valueAsNumber);
      const endSeconds = Number((form.elements.namedItem('end') as HTMLInputElement).valueAsNumber);
      if (!Number.isFinite(startSeconds) || !Number.isFinite(endSeconds) || startSeconds < 0 || endSeconds <= startSeconds
          || endSeconds > buttons.duration) { reportError(t('routeSegment.invalid')); return; }
      request = { startSeconds, endSeconds };
    }
    entry.busy = true;
    const bound = entry.binding;
    stopReading(entry);
    update();
    try {
      const result = request ? await api.setRouteSegment(source.id, request) : await api.clearRouteSegment(source.id);
      if (entry.binding === bound) { entry.status = result; entry.unreachable = false; }
    } catch (error) {
      if (entries.get(source.id) === entry && entry.binding === bound)
        reportError(error instanceof Error ? error.message : t('routeSegment.writeFailed'));
    } finally {
      entry.busy = false;
      update();
      poll();
    }
  }

  function stop() {
    if (timer !== undefined) clearInterval(timer);
    timer = undefined;
    for (const entry of entries.values()) stopReading(entry);
  }

  return { render, update, onToggle, submit, stop, visibilityChanged() { if (document.hidden) stop(); else update(); } };
}

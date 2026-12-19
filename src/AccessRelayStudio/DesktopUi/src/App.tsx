import { useCallback, useEffect, useState } from 'react';
import { desktop, isDesignPreview } from './api';
import type { StudioState, StudioStatus } from './api';
import { Button, DiscardDialog, Icon, Modal, Notice, hasUnsavedChanges, subscribeUnsavedChanges } from './ui';
import { WorkspacePage } from './pages/WorkspacePage';
import type { GameAddonDescriptor } from './pages/GameAddonPage';
import { AnnouncementContext, LiveAnnouncements, useStatusAnnouncements } from './announcements';
import { useNarration } from './narration';
import { currentTheme, initializeTheme, saveTheme, type Theme } from './theme';
import { SwitchNavigation } from './SwitchNavigation';
import { GamePluginProvider } from './game-plugins/registry';
import { workspaceModule } from './WorkspaceModule';

const ControllerPage = workspaceModule(() => import('./pages/ControllerPage').then(module => module.ControllerPage));
const SettingsPage = workspaceModule(() => import('./pages/SettingsPage').then(module => module.SettingsPage));
const VoicePage = workspaceModule(() => import('./pages/VoicePage').then(module => module.VoicePage));
const VisionPage = workspaceModule(() => import('./pages/VisionPage').then(module => module.VisionPage));
const TrainingJobsPanel = workspaceModule(() => import('./pages/TrainingJobsPanel').then(module => module.TrainingJobsPanel));
const MarketplacePage = workspaceModule(() => import('./pages/MarketplacePage').then(module => module.MarketplacePage));
const GameAddonPage = workspaceModule(() => import('./pages/GameAddonPage').then(module => module.GameAddonPage));

type Page = 'workspace' | 'controller' | 'vision' | 'training' | 'voice' | 'marketplace' | 'gameAddon' | 'settings';
const navigation: { id: Page; label: string; icon: string }[] = [
  { id: 'workspace', label: 'Workspace', icon: 'dashboard' },
  { id: 'controller', label: 'Controller', icon: 'gamepad' },
  { id: 'vision', label: 'Live Gameplay', icon: 'camera' },
  { id: 'training', label: 'Model Training', icon: 'book' },
  { id: 'voice', label: 'Voice', icon: 'audio' },
  { id: 'marketplace', label: 'Add-Ons', icon: 'store' }
];
// Only mounted by opt-in verification runs. Keep render counting off the native message bridge.
function TraceCommit() {
  useEffect(() => { window.dispatchEvent(new Event('accessrelay-benchmark-commit')); });
  return null;
}

export function App() {
  const [navigationRequest, setNavigationRequest] = useState(0);
  const [collapsedNav, setCollapsedNav] = useState(() =>
    typeof window !== 'undefined' && typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 1080px)').matches);
  useEffect(() => {
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return;
    const media = window.matchMedia('(max-width: 1080px)');
    const update = () => setCollapsedNav(media.matches);
    update();
    media.addEventListener('change', update);
    return () => media.removeEventListener('change', update);
  }, []);
  const [theme, setTheme] = useState<Theme>(currentTheme);
  useEffect(() => {
    const imported = () => { initializeTheme(); setTheme(currentTheme()); };
    window.addEventListener('accessrelay.theme-imported', imported);
    return () => window.removeEventListener('accessrelay.theme-imported', imported);
  }, []);
  useEffect(() => { void desktop.command('app.themeSet', { theme }).catch(() => {}); }, [theme]);
  const [page, setPage] = useState<Page>('workspace');
  const [openingError, setOpeningError] = useState('');
  const [openingAttempt, retryOpening] = useState(0);
  const [stopMessage, setStopMessage] = useState('');
  const [pendingPage, setPendingPage] = useState<Page | null>(null);
  const [activeGameAddon, setActiveGameAddon] = useState<GameAddonDescriptor | null>(null);
  const [state, setState] = useState<StudioState | null>(null);
  const loaded = state !== null;
  useEffect(() => {
    if (!loaded) return;
    let id = requestAnimationFrame(() => {
      id = requestAnimationFrame(() => { void desktop.command('app.firstFrame').catch(() => {}); });
    });
    return () => cancelAnimationFrame(id);
  }, [loaded]);
  const traceHome = state?.settings?.benchmarkTrace === true;
  useEffect(() => {
    if (!traceHome) return;
    const mark = (stage: 'commit' | 'frame' | 'input') => {
      void desktop.command('app.benchmark', { stage }).catch(() => {});
    };
    mark('commit');
    // Two callbacks bound the first paint opportunity. External focus remains the timing endpoint.
    let frame = requestAnimationFrame(() => { frame = requestAnimationFrame(() => mark('frame')); });
    const stop = () => {
      window.removeEventListener('pointerdown', input, true);
      window.removeEventListener('keydown', input, true);
    };
    function input(event: Event) {
      if (!event.isTrusted) return;
      stop();
      mark('input');
    }
    window.addEventListener('pointerdown', input, true);
    window.addEventListener('keydown', input, true);
    return () => { cancelAnimationFrame(frame); stop(); };
  }, [traceHome]);
  const [status, setStatus] = useState<StudioStatus>({});
  const [error, setError] = useState('');
  const [bootError, setBootError] = useState('');
  const [dismissedOffers, setDismissedOffers] = useState('');
  const [dismissedStudio, setDismissedStudio] = useState('');
  const [closeRequested, setCloseRequested] = useState(false), [closing, setClosing] = useState(false);
  const navigate = useCallback((next: Page) => {
    if (next === page) return;
    if (hasUnsavedChanges()) setPendingPage(next); else setPage(next);
  }, [page]);
  const bootstrap = useCallback(async () => {
    setBootError('');
    try { const result = await desktop.command('app.bootstrap', { home: true }); setState(result); }
    catch (e) { setBootError(e instanceof Error ? e.message : String(e)); }
  }, []);
  useEffect(() => {
    const unsubscribe = desktop.subscribe(message => {
      if (message.type === 'snapshot') {
        // A full snapshot already contains newer status for every workspace.
        // Drop overrides from the previous tick until the next live update.
        setStatus({});
        setState(message.state);
      }
      if (message.type === 'status') setStatus(message.status);
      if (message.type === 'closeRequested') { setPendingPage(null); setCloseRequested(true); }
    });
    void bootstrap();
    return unsubscribe;
  }, [bootstrap]);
  useEffect(() => subscribeUnsavedChanges(dirty => {
    void desktop.command('app.draftState', { dirty }).catch(() => {});
  }), []);
  useEffect(() => {
    let latest = 0;
    const presentation = () => {
      const request = ++latest;
      setOpeningError('');
      void desktop.command('app.page', { page, visible: !document.hidden }).catch(reason => {
        if (request === latest) setOpeningError(reason instanceof Error ? reason.message : String(reason));
      });
    };
    presentation(); document.addEventListener('visibilitychange', presentation);
    return () => { latest++; document.removeEventListener('visibilitychange', presentation); };
  }, [page, openingAttempt]);
  const invoke = useCallback(async (method: string, args: any = {}) => {
    try { return await desktop.command(method, args); }
    catch (e) { const message = e instanceof Error ? e.message : String(e); setError(message); throw e; }
  }, []);
  const controllerCommand = useCallback((action: string, args?: any) => invoke('controller.' + action, args), [invoke]);
  const visionCommand = useCallback((action: string, args?: any) => invoke('vision.' + action, args), [invoke]);
  // The voice page reports command errors inline, including live setting changes.
  const voiceCommand = useCallback((action: string, args?: any) => desktop.command('voice.' + action, args), []);
  const appCommand = useCallback((action: string, args?: any) => invoke('app.' + action, args), [invoke]);
  const stopAll = useCallback(async () => {
    setStopMessage('');
    window.dispatchEvent(new Event('accessrelay-stop-all'));
    try { const result = await appCommand('stopAll'); setStopMessage(result?.message || 'Processing stopped.'); }
    catch { /* Shared error notification */ }
  }, [appCommand]);
  useEffect(() => {
    if (!loaded) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'F9' || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      event.preventDefault();
      if (!event.repeat) void stopAll();
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [loaded, stopAll]);
  const marketplaceCommand = useCallback((action: string, args?: any) => invoke('app.marketplace.' + action, args), [invoke]);
  const controllerStatus = status.controller || state?.controller?.status || {};
  const voiceStatus = status.voice || state?.voice?.status || {};
  const visionStatus = status.vision || state?.vision?.status || {};
  const captureWindow = { detached: (status.gameplayWindow || state?.gameplayWindow)?.detached ?? false,
    detach: () => appCommand('gameplayDetach'), attach: () => appCommand('gameplayAttach') };
  const announcement = useStatusAnnouncements(!!state, controllerStatus, voiceStatus, visionStatus, error);
  const currentLabel = page === 'settings'
    ? 'Settings'
    : page === 'gameAddon'
      ? (activeGameAddon?.title || 'Game Add-On')
      : navigation.find(item => item.id === page)?.label || 'Workspace';
  useNarration(state?.settings?.narration, currentLabel, announcement);
  if (!state) return <main className="loading-shell"><div className="loading-content">
    <img src="./brand.png" alt="" /><h1>AccessRelay Studio</h1>
    <p>{bootError || 'Opening your workspace…'}</p>
    {bootError ? <Button variant="primary" onClick={() => void bootstrap()}>Try again</Button> : <Icon name="loader" className="spin" />}
  </div></main>;
  const preparing = page !== 'workspace' && state.preparedPage !== undefined && state.preparedPage !== page;
  const requestedPlugin = preparing ? undefined : page === 'training' ? state.vision?.selectedPluginId : page === 'gameAddon' ? activeGameAddon?.pluginId : undefined;
  return <GamePluginProvider descriptors={state.gamePlugins} requested={requestedPlugin}><AnnouncementContext.Provider value={announcement}><div className="app-shell">
    {traceHome && <TraceCommit />}
    <LiveAnnouncements />
    <aside className="sidebar" aria-label="Main navigation">
      <div className="brand"><img src="./brand.png" alt="" /><div className="brand-name">AccessRelay<span>Studio</span></div></div>
      <nav className="primary-nav" aria-label="Studio pages">{navigation.map(item => {
        const isActive = page === item.id || (item.id === 'marketplace' && page === 'gameAddon');
        return <Button variant="unstyled" type="button" key={item.id}
          className={'nav-item' + (isActive ? ' active' : '')} onClick={() => navigate(item.id)}
          aria-label={item.label} aria-current={isActive ? 'page' : undefined} title={collapsedNav ? item.label : undefined}>
          <Icon name={item.icon} size={21} /><span>{item.label}</span>{isActive && <span className="nav-active-mark" />}
        </Button>;
      })}</nav>
      <div className="sidebar-bottom">
        <Button variant="unstyled" type="button" className={'nav-item' + (page === 'settings' ? ' active' : '')} onClick={() => navigate('settings')}
          aria-current={page === 'settings' ? 'page' : undefined} aria-label="Settings" title={collapsedNav ? 'Settings' : undefined}><Icon name="settings" size={21} /><span>Settings</span></Button>
      </div>
    </aside>
    <div className="app-content">
      {isDesignPreview && <div className="preview-banner">Design preview — no hardware, capture or audio sessions are connected.</div>}
      <header className="app-topbar">
        <div className="topbar-breadcrumb"><span>Studio</span>
          {page === 'gameAddon' && <><Icon name="chevronRight" size={15} /><span>Add-Ons</span></>}
          <Icon name="chevronRight" size={15} /><strong aria-live="polite" aria-atomic="true">{currentLabel}</strong></div>
        <div className="topbar-actions">
          {page === 'workspace' && state.settings?.nativeHome && <Button onClick={() => {
            void appCommand('nativeHome').catch(() => {});
          }}>Player Home</Button>}
          <Button variant="danger" aria-keyshortcuts="F9" title="Stop All (F9)" onClick={stopAll}>Stop All</Button>
          <span className="sr-only" role="status">{stopMessage}</span>
          <Button className="theme-toggle" onClick={() => { const next = theme === 'light' ? 'dark' : 'light'; saveTheme(next); setTheme(next); }}
            aria-label={theme === 'light' ? 'Switch to dark mode' : 'Switch to light mode'}>
            <Icon name={theme === 'light' ? 'moon' : 'sun'} size={18} />{theme === 'light' ? 'Dark mode' : 'Light mode'}
          </Button>
        </div>
      </header>
      <main className="app-main" id="main-content" aria-label={currentLabel} aria-busy={preparing && !openingError}><div className="content-width">
        {state.studioUpdate?.phase === 'ready' && state.studioUpdate.version !== dismissedStudio &&
          <div className="update-notice"><Notice tone="success"><div className="row">
            <span>{state.studioUpdate.message}</span>
            <Button onClick={() => setDismissedStudio(state.studioUpdate?.version ?? '')}>Dismiss</Button>
          </div></Notice></div>}
        {page !== 'marketplace' && state.addOnUpdates && state.addOnUpdates.key !== dismissedOffers &&
          <div className="update-notice"><Notice><div className="row">
            <span>{state.addOnUpdates.name ? 'An update is available for ' + state.addOnUpdates.name + '.'
              : state.addOnUpdates.count === 1 ? 'One add-on update is available.' : state.addOnUpdates.count + ' add-on updates are available.'}</span>
            <Button variant="primary" onClick={() => navigate('marketplace')}>Review updates</Button>
            <Button onClick={() => setDismissedOffers(state.addOnUpdates?.key ?? '')}>Later</Button>
          </div></Notice></div>}
        {preparing ? openingError ? <Notice tone="danger">{openingError}
          <Button onClick={() => retryOpening(value => value + 1)}>Try again</Button>
        </Notice> : <p role="status">Opening {currentLabel}…</p> : <>
        {page === 'workspace' && <WorkspacePage state={state} status={{ controller: controllerStatus, voice: voiceStatus, vision: visionStatus, system: status.system || state.system }}
          command={invoke} navigate={navigate} />}
        {page === 'controller' && <ControllerPage state={{ ...state.controller, directXbox: (status.vision?.xbox ?? state.vision?.xbox)?.direct }} status={controllerStatus} command={controllerCommand} />}
        {page === 'vision' && <VisionPage state={state.vision || {}} status={visionStatus} command={visionCommand} mode="live" captureWindow={captureWindow} />}
        {page === 'training' && <div className="page-stack"><VisionPage state={state.vision || {}} status={visionStatus} command={visionCommand} mode="training" captureWindow={captureWindow} openMarketplace={() => navigate('marketplace')} />
          <details><summary>Assistant offline workflows</summary><TrainingJobsPanel initial={state.settings?.assistant} command={appCommand} /></details></div>}
        {page === 'voice' && <VoicePage state={state.voice || {}} status={voiceStatus} command={voiceCommand} />}
        {page === 'marketplace' && <MarketplacePage state={state.marketplace || {}} installedPlugins={state.vision?.plugins || []} gameDescriptors={state.gamePlugins || []} command={marketplaceCommand}
          openGameAddon={async addon => {
            if (state.vision?.selectedPluginId !== addon.pluginId) await visionCommand('pluginSelect', { id: addon.pluginId });
            setActiveGameAddon(addon);
            navigate('gameAddon');
          }}
          openTraining={async pluginId => {
            if (state.vision?.selectedPluginId !== pluginId) await visionCommand('pluginSelect', { id: pluginId });
            navigate('training');
          }} />}
        {page === 'gameAddon' && activeGameAddon && <GameAddonPage state={state.vision || {}} status={visionStatus} command={visionCommand}
          controller={{ state: state.controller || {}, status: controllerStatus, command: controllerCommand }}
          addon={activeGameAddon} gameDescriptors={state.gamePlugins || []} captureWindow={captureWindow} onBack={() => navigate('marketplace')}
          openTraining={async pluginId => {
            if (state.vision?.selectedPluginId !== pluginId) await visionCommand('pluginSelect', { id: pluginId });
            navigate('training');
          }} />}
        {page === 'settings' && <SettingsPage state={{ ...state.settings, studioUpdate: state.studioUpdate, narrationStatus: status.narration, version: state.version, controller: state.controller }}
          status={controllerStatus} command={appCommand} openSwitchNavigation={() => setNavigationRequest(value => value + 1)} />}
        </>}
      </div></main>
    </div>
    <SwitchNavigation controller={state.controller || {}} status={controllerStatus} command={controllerCommand}
      showLauncher={false} openRequest={navigationRequest} />
    {error && <div className="toast"><Notice tone="danger" announce={false}><div className="row"><span>{error}</span>
      <Button variant="dismiss" className="icon-button" aria-label="Dismiss message" onClick={() => setError('')}><Icon name="x" size={16} /></Button></div></Notice></div>}
    <DiscardDialog open={pendingPage !== null} onKeep={() => setPendingPage(null)} onDiscard={() => { if (pendingPage) setPage(pendingPage); setPendingPage(null); }} />
    <Modal open={closeRequested} onClose={() => { if (!closing) setCloseRequested(false); }} title="Close Studio and discard unsaved work?"
      description="There are edits or controller recordings that have not been saved. Keep editing to save them before you close."
      footer={<><Button variant="danger" busy={closing} onClick={async () => { setClosing(true); try { await appCommand('close', { discard: true }); } catch { setClosing(false); } }}>Close and discard</Button>
        <Button variant="primary" disabled={closing} onClick={() => setCloseRequested(false)}>Keep editing</Button></>} />
  </div></AnnouncementContext.Provider></GamePluginProvider>;
}

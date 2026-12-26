import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { desktop, isDesignPreview } from './api';
import type { StudioState, StudioStatus } from './api';
import { Button, DiscardDialog, Icon, Modal, NavItem, Notice, hasUnsavedChanges, subscribeUnsavedChanges } from './ui';
import { useAppSounds } from './buttonSounds';
import { DashboardPage } from './pages/DashboardPage';
import { VisionPage as GameplayPage } from './pages/VisionPage';
import type { GameAddonDescriptor } from './pages/GameAddonPage';
import { getGameMeta } from './games';
import { AnnouncementContext, LiveAnnouncements, useStatusAnnouncements } from './announcements';
import { useNarration } from './narration';
import { initializeTheme, refreshThemes, saveTheme, useTheme } from './theme';
import { SwitchNavigation } from './SwitchNavigation';
import { GamePluginProvider } from './game-plugins/registry';
import { workspaceModule } from './WorkspaceModule';
import { NotificationCenter, NotificationToasts, recordError, useNotifications, type StandingNotice } from './NotificationCenter';
import { ProfileMenu, useXboxAccount } from './ProfileMenu';

const ControllerPage = workspaceModule(() => import('./pages/ControllerPage').then(module => module.ControllerPage), 'Controls');
const ScriptBuilderPage = workspaceModule(() => import('./pages/ScriptBuilderPage').then(module => module.ScriptBuilderPage), 'Script Builder');
const SettingsPage = workspaceModule(() => import('./pages/SettingsPage').then(module => module.SettingsPage), 'Settings');
const VoicePage = workspaceModule(() => import('./pages/VoicePage').then(module => module.VoicePage), 'Voice');
const VisionPage = workspaceModule({ default: GameplayPage }, 'Capture');
const LibraryPage = workspaceModule(() => import('./pages/LibraryPage').then(module => module.LibraryPage), 'Library');
const PluginsPage = workspaceModule(() => import('./pages/PluginsPage').then(module => module.PluginsPage), 'Add-ons');
const MarketplacePage = workspaceModule(() => import('./pages/MarketplacePage').then(module => module.MarketplacePage), 'Marketplace');
const GameAddonPage = workspaceModule(() => import('./pages/GameAddonPage').then(module => module.GameAddonPage), 'Game add-on');
const WorkspacePluginPage = workspaceModule(() => import('./pages/WorkspacePluginPage').then(module => module.WorkspacePluginPage), 'Workspace add-on');

type BuiltInPage = 'dashboard' | 'controller' | 'scripts' | 'vision' | 'voice' | 'library' | 'plugins' | 'marketplace' | 'gameAddon' | 'settings';
type Page = BuiltInPage | `workspace:${string}`;
function preloadPage(next: Page) {
  if (next.startsWith('workspace:')) { WorkspacePluginPage.preload(); return; }
  switch (next) {
    case 'controller': ControllerPage.preload(); break;
    case 'scripts': ScriptBuilderPage.preload(); break;
    case 'settings': SettingsPage.preload(); break;
    case 'voice': VoicePage.preload(); break;
    case 'library': LibraryPage.preload(); break;
    case 'plugins': PluginsPage.preload(); break;
    case 'marketplace': MarketplacePage.preload(); break;
    case 'gameAddon': GameAddonPage.preload(); break;
    default: break;
  }
}
const navigation: { id: Page; label: string; icon: string }[] = [
  { id: 'dashboard', label: 'Dashboard', icon: 'dashboard' },
  { id: 'controller', label: 'Controls', icon: 'gamepad' },
  { id: 'scripts', label: 'Script Builder', icon: 'code' },
  { id: 'vision', label: 'Capture', icon: 'camera' },
  { id: 'voice', label: 'Voice', icon: 'audio' },
  { id: 'library', label: 'Library', icon: 'library' },
  { id: 'plugins', label: 'Add-ons', icon: 'plugins' },
  { id: 'marketplace', label: 'Marketplace', icon: 'store' }
];
// Only mounted by opt-in verification runs. Keep render counting off the native message bridge.
function TraceCommit() {
  useEffect(() => { window.dispatchEvent(new Event('accessrelay-benchmark-commit')); });
  return null;
}

export function App() {
  const { muted, toggleSounds } = useAppSounds();
  const soundLabel = muted ? 'Unmute app sounds' : 'Mute app sounds';
  const [navigationRequest, setNavigationRequest] = useState(0);
  const [settingsTab, setSettingsTab] = useState<import('./pages/SettingsPage').SettingsTab>('general');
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
  const { mode: theme, custom: customTheme } = useTheme();
  useEffect(() => {
    window.addEventListener('accessrelay.theme-imported', initializeTheme);
    return () => window.removeEventListener('accessrelay.theme-imported', initializeTheme);
  }, []);
  const [page, setPage] = useState<Page>('dashboard');
  const [openingError, setOpeningError] = useState('');
  const [openingAttempt, retryOpening] = useState(0);
  const [stopMessage, setStopMessage] = useState('');
  const [pendingPage, setPendingPage] = useState<{ page: Page; addon?: GameAddonDescriptor | null; closePluginId?: string } | null>(null);
  const [activeGameAddon, setActiveGameAddon] = useState<GameAddonDescriptor | null>(null);
  const [openPluginTabs, setOpenPluginTabs] = useState<GameAddonDescriptor[]>([]);
  const [lastMainPage, setLastMainPage] = useState<Exclude<Page, 'gameAddon'>>('dashboard');
  const [dismissedRunningPluginId, setDismissedRunningPluginId] = useState('');
  const [launchingPlayer, setLaunchingPlayer] = useState(false);
  const [state, setState] = useState<StudioState | null>(null);
  const loaded = state !== null;
  const themes = state?.themes;
  const themeKey = customTheme && `${customTheme.id}@${customTheme.version}`;
  // The host needs the installed add-ons before it can find a theme's colors, so it is asked again once they load.
  useEffect(() => {
    void desktop.command('app.themeSet', customTheme ? { theme, id: customTheme.id } : { theme }).catch(() => {});
  }, [theme, themeKey, !!customTheme && loaded]);
  useEffect(() => { if (themes) refreshThemes(themes); }, [themes]);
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
  const [localUpdateRequested, setLocalUpdateRequested] = useState('');
  const [closeRequested, setCloseRequested] = useState(false), [closing, setClosing] = useState(false);
  const [voiceTab, setVoiceTab] = useState<'live' | 'soundboard'>('live');
  const navigate = useCallback((next: Page, initialVoiceTab: 'live' | 'soundboard' = 'live') => {
    if (next === page) return;
    if (next === 'voice') setVoiceTab(initialVoiceTab);
    preloadPage(next);
    if (hasUnsavedChanges()) setPendingPage({ page: next }); else setPage(next);
  }, [page]);
  const [marketplaceCategory, setMarketplaceCategory] = useState<'all' | 'voice-models' | 'speech-models' | 'transcription-models' | 'llm-models' | 'theme'>('all');
  const openThemes = () => { setMarketplaceCategory('theme'); navigate('marketplace'); };
  const openModels = () => { setMarketplaceCategory('voice-models'); navigate('marketplace'); };
  const openTranscriptionModels = () => { setMarketplaceCategory('transcription-models'); navigate('marketplace'); };
  const openSpeechModels = () => { setMarketplaceCategory('speech-models'); navigate('marketplace'); };
  const openLanguageModels = () => { setMarketplaceCategory('llm-models'); navigate('marketplace'); };
  const openMarketplaceCategory = useCallback((cat: 'all' | 'voice-models' | 'speech-models' | 'transcription-models' | 'llm-models' | 'theme') => {
    setMarketplaceCategory(cat);
    navigate('marketplace');
  }, [navigate]);
  const openSettingsTab = useCallback((tab: import('./pages/SettingsPage').SettingsTab = 'general') => {
    setSettingsTab(tab);
    navigate('settings');
  }, [navigate]);
  useEffect(() => { if (page !== 'marketplace') setMarketplaceCategory('all'); }, [page]);
  useEffect(() => {
    if (page !== 'gameAddon') setLastMainPage(page);
  }, [page]);
  useEffect(() => { setError(''); }, [page]);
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
  const reportError = useCallback((message: string) => { setError(message); recordError(message); }, []);
  const invoke = useCallback(async (method: string, args: any = {}) => {
    try { return await desktop.command(method, args); }
    catch (e) { reportError(e instanceof Error ? e.message : String(e)); throw e; }
  }, [reportError]);
  // Feature pages render command errors inline; avoid duplicating them in a global toast.
  const controllerCommand = useCallback((action: string, args?: any) => desktop.command('controller.' + action, args), []);
  const visionCommand = useCallback((action: string, args?: any) => desktop.command('vision.' + action, args), []);
  const voiceCommand = useCallback((action: string, args?: any, files?: File[]) => desktop.command('voice.' + action, args, files), []);
  const marketplaceCommand = useCallback((action: string, args?: any) => desktop.command('app.marketplace.' + action, args), []);
  const pcLibraryCommand = useCallback((action: string, args?: any) => desktop.command('app.library.' + action, args), []);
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
  const controllerStatus = status.controller || state?.controller?.status || {};
  const modelCommand = useCallback((action: string, args?: any) => desktop.command('app.models.' + action, args), []);
  const llmCommand = useCallback((action: string, args?: any) => desktop.command('app.llm.' + action, args), []);
  const voiceStatus = status.voice || state?.voice?.status || {};
  const visionStatus = status.vision || state?.vision?.status || {};
  const selectedPluginId = state?.vision?.selectedPluginId ?? '';
  const runningPluginId = (visionStatus.session?.running || visionStatus.armed) && selectedPluginId ? selectedPluginId : '';
  useEffect(() => {
    if (!runningPluginId) {
      if (dismissedRunningPluginId) setDismissedRunningPluginId('');
      return;
    }
    if (dismissedRunningPluginId === runningPluginId) return;
    setOpenPluginTabs(prev => {
      if (prev.some(item => item.pluginId === runningPluginId)) return prev;
      const descriptor = (state?.gamePlugins || []).find((d: any) => d.id === runningPluginId);
      const pluginInfo = (state?.vision?.plugins || []).find((p: any) => p.id === runningPluginId);
      const entry = (state?.marketplace?.entries || []).find((e: any) => e.id === runningPluginId || e.trainingPluginId === runningPluginId);
      return [...prev, {
        gameId: entry?.gameId || runningPluginId,
        pluginId: runningPluginId,
        title: pluginInfo?.name || entry?.name || runningPluginId,
        coverUrl: descriptor?.coverUrl || entry?.coverUrl || null
      }];
    });
  }, [runningPluginId, dismissedRunningPluginId, state?.gamePlugins, state?.vision?.plugins, state?.marketplace?.entries]);
  const upsertPluginTab = useCallback((addon: GameAddonDescriptor) => {
    setDismissedRunningPluginId(current => (current === addon.pluginId ? '' : current));
    setOpenPluginTabs(prev => {
      const index = prev.findIndex(item => item.pluginId === addon.pluginId);
      if (index < 0) return [...prev, addon];
      const next = [...prev];
      next[index] = { ...prev[index], ...addon };
      return next;
    });
  }, []);
  const applyPendingNavigation = useCallback((target: { page: Page; addon?: GameAddonDescriptor | null; closePluginId?: string }) => {
    if (target.closePluginId) {
      const closingId = target.closePluginId;
      setOpenPluginTabs(prev => prev.filter(item => item.pluginId !== closingId));
      if (runningPluginId === closingId) setDismissedRunningPluginId(closingId);
    }
    if (target.page === 'gameAddon' && target.addon) {
      upsertPluginTab(target.addon);
      setActiveGameAddon(target.addon);
    } else if (target.addon === null) {
      setActiveGameAddon(null);
    }
    setPage(target.page);
  }, [runningPluginId, upsertPluginTab]);
  const openPluginTab = useCallback(async (addon: GameAddonDescriptor) => {
    upsertPluginTab(addon);
    const companion = state?.vision?.plugins?.some((plugin: any) => plugin.id === addon.pluginId && plugin.movement);
    if (!companion && state?.vision?.selectedPluginId !== addon.pluginId && !visionStatus.session?.running) {
      await visionCommand('pluginSelect', { id: addon.pluginId });
    }
    if (page === 'gameAddon' && activeGameAddon?.pluginId === addon.pluginId) return;
    preloadPage('gameAddon');
    if (hasUnsavedChanges()) setPendingPage({ page: 'gameAddon', addon });
    else { setActiveGameAddon(addon); setPage('gameAddon'); }
  }, [activeGameAddon?.pluginId, page, state?.vision?.selectedPluginId, state?.vision?.plugins, upsertPluginTab, visionCommand, visionStatus.session?.running]);
  const closePluginTab = useCallback((pluginId: string) => {
    const remaining = openPluginTabs.filter(item => item.pluginId !== pluginId);
    const closingActive = page === 'gameAddon' && activeGameAddon?.pluginId === pluginId;
    if (!closingActive) {
      setOpenPluginTabs(remaining);
      if (runningPluginId === pluginId) setDismissedRunningPluginId(pluginId);
      if (activeGameAddon?.pluginId === pluginId) setActiveGameAddon(null);
      return;
    }
    const target = remaining.length > 0
      ? { page: 'gameAddon' as Page, addon: remaining[remaining.length - 1], closePluginId: pluginId }
      : { page: lastMainPage, addon: null, closePluginId: pluginId };
    if (hasUnsavedChanges()) setPendingPage(target);
    else applyPendingNavigation(target);
  }, [activeGameAddon?.pluginId, applyPendingNavigation, lastMainPage, openPluginTabs, page, runningPluginId]);
  const captureWindow = { detached: (status.gameplayWindow || state?.gameplayWindow)?.detached ?? false,
    detach: () => appCommand('gameplayDetach'), attach: () => appCommand('gameplayAttach') };
  const xbox = visionStatus.xbox ?? state?.vision?.xbox;
  const [account, reloadAccount] = useXboxAccount(loaded, xbox?.signedIn);
  const lastActivation = useRef('');
  const automatic = xbox?.automaticPlugin;
  useEffect(() => {
    if (!automatic?.activation || automatic.activation === lastActivation.current) return;
    lastActivation.current = automatic.activation;
    if (hasUnsavedChanges()) return;
    const descriptor = state?.gamePlugins?.find((plugin: any) => plugin.id === automatic.id);
    const addon = { pluginId: automatic.id, gameId: automatic.id, title: automatic.name, coverUrl: descriptor?.coverUrl };
    preloadPage('gameAddon');
    applyPendingNavigation({ page: 'gameAddon', addon });
  }, [automatic, applyPendingNavigation, state?.gamePlugins]);
  // An add-on's notification can open its page.
  const openAddOn = useCallback((id: string) => {
    const plugin = state?.vision?.plugins?.find((item: any) => item.id === id);
    if (!plugin) { reportError('This add-on is no longer installed.'); return; }
    const descriptor = state?.gamePlugins?.find(item => item.id === id);
    void openPluginTab({ pluginId: id, gameId: id, title: plugin.name, coverUrl: descriptor?.coverUrl })
      .catch(e => reportError(e instanceof Error ? e.message : String(e)));
  }, [openPluginTab, reportError, state?.gamePlugins, state?.vision?.plugins]);
  const studioUpdate = state?.studioUpdate, addOnUpdates = state?.addOnUpdates;
  const standing = useMemo(() => {
    const notices: StandingNotice[] = [];
    if (studioUpdate?.phase === 'ready') notices.push({ id: 'studio-ready-' + studioUpdate.version, tone: 'success', message: studioUpdate.message, action: null });
    if (studioUpdate?.phase === 'local' && studioUpdate.available) {
      const { commit, count } = studioUpdate.available;
      notices.push({
        id: 'studio-local-' + commit, busy: studioUpdate.localUpdating,
        // Settings already has this update button.
        hideToast: page === 'settings',
        message: studioUpdate.localUpdating || localUpdateRequested === commit ? studioUpdate.message
          : `A newer Studio build is ready to install (${count} ${count === 1 ? 'change' : 'changes'}). Save your work first.`,
        action: { label: 'Update and restart Studio', primary: true, run: () => { setLocalUpdateRequested(commit); void invoke('app.updateLocalStudio').catch(() => {}); } }
      });
    }
    if (addOnUpdates) notices.push({
      id: 'add-ons-' + addOnUpdates.key, hideToast: page === 'marketplace',
      message: addOnUpdates.name ? 'An update is available for ' + addOnUpdates.name + '.'
        : addOnUpdates.count === 1 ? 'One add-on update is available.' : addOnUpdates.count + ' add-on updates are available.',
      action: { label: 'Review updates', primary: true, run: () => navigate('marketplace') }
    });
    return notices;
  }, [addOnUpdates, invoke, localUpdateRequested, navigate, page, studioUpdate]);
  const notifications = useNotifications(loaded, standing, openAddOn);
  const recentSourceId = visionStatus.selectedSourceId ?? state?.vision?.selectedSourceId;
  const visionRunning = !!(visionStatus.session?.running || visionStatus.running || visionStatus.training?.isRecording || visionStatus.recording?.isRecording);
  const savingClip = !!(visionStatus.training?.hasTake && !visionStatus.training?.isRecording && !visionStatus.training?.isFinalized);
  const playerBusy = launchingPlayer || !!(visionStatus.stopping || savingClip || xbox?.closing || visionStatus.busy || xbox?.discovering);
  const playerLabel = xbox?.direct
    ? (xbox.connected ? 'Show Xbox player' : xbox.signedIn ? 'Launch media player (saved Xbox console)' : 'Open Capture to sign in to Xbox')
    : (recentSourceId ? 'Launch media player (recent connection)' : 'Open Capture to choose a connection');
  const launchMediaPlayer = async () => {
    if (playerBusy) return;
    if (xbox?.direct) {
      if (!xbox.connected && !xbox.signedIn) { navigate('vision'); return; }
      setLaunchingPlayer(true);
      try { await invoke(xbox.connected ? 'vision.xboxShowPlayer' : 'vision.xboxConnect'); }
      catch { /* Handled by invoke error toast */ }
      finally { setLaunchingPlayer(false); }
      return;
    }
    if (!recentSourceId) { navigate('vision'); return; }
    setLaunchingPlayer(true);
    try {
      if (!visionRunning) await invoke('vision.start', { loadModel: !!state?.vision?.selectedModelId });
      if (!captureWindow.detached) await invoke('app.gameplayDetach');
    } catch { /* Handled by invoke error toast */ }
    finally { setLaunchingPlayer(false); }
  };
  const announcement = useStatusAnnouncements(!!state, controllerStatus, voiceStatus, visionStatus, error);
  const workspacePlugins = state?.workspacePlugins ?? [];
  const combinedDescriptors = useMemo(
    () => [...(state?.gamePlugins || []), ...(state?.workspacePlugins || [])],
    [state?.gamePlugins, state?.workspacePlugins],
  );
  const allNavItems: { id: Page; label: string; icon: string }[] = useMemo(() => [
    ...navigation,
    ...workspacePlugins.map(ws => ({
      id: `workspace:${ws.sidebarPage.id}` as Page,
      label: ws.sidebarPage.label,
      icon: ws.sidebarPage.icon || 'code',
    })),
  ], [workspacePlugins]);
  const activeWorkspace = page.startsWith('workspace:')
    ? workspacePlugins.find(ws => ws.sidebarPage.id === page.slice(10)) ?? null
    : null;
  const currentLabel = page === 'settings'
    ? 'Settings'
    : page === 'gameAddon'
      ? (activeGameAddon?.title || 'Game add-on')
      : allNavItems.find(item => item.id === page)?.label || 'Dashboard';
  const mainTabPage = page === 'gameAddon' ? lastMainPage : page;
  const mainTabItem = allNavItems.find(item => item.id === mainTabPage);
  const mainTabLabel = mainTabPage === 'settings' ? 'Settings' : mainTabItem?.label || 'Dashboard';
  const mainTabIcon = mainTabPage === 'settings' ? 'settings' : mainTabItem?.icon || 'dashboard';
  useNarration(state?.settings?.narration, currentLabel, announcement);
  if (!state) return <main className="loading-shell"><div className="loading-content">
    <div className="splash-badge">
      <div className="splash-halo" aria-hidden="true" />
      <div className="splash-ring"><img src="./brand.svg" alt="" /></div>
    </div>
    <h1>AccessRelay Studio</h1>
    {!bootError && <div className="splash-track" role="progressbar" aria-label="Loading AccessRelay Studio">
      <div className="splash-fill" />
    </div>}
    <p>{bootError || 'Opening AccessRelay Studio…'}</p>
    {bootError && <Button variant="primary" onClick={() => void bootstrap()}>Try again</Button>}
  </div></main>;
  const preparing = page !== 'dashboard' && !page.startsWith('workspace:') && state.preparedPage !== undefined && state.preparedPage !== page;
  const requestedPlugin = preparing ? undefined : page === 'gameAddon' ? activeGameAddon?.pluginId : activeWorkspace?.id;
  return <GamePluginProvider descriptors={combinedDescriptors} requested={requestedPlugin}><AnnouncementContext.Provider value={announcement}><div className="app-shell">
    {traceHome && <TraceCommit />}
    <LiveAnnouncements />
    <aside className="sidebar" aria-label="Main navigation">
      <div className="brand"><img src="./brand.svg" alt="" /><div className="brand-name">AccessRelay<span>Studio</span></div></div>
      <nav className="primary-nav" aria-label="Studio pages">{allNavItems.map(item =>
        <NavItem key={item.id} label={item.label} icon={item.icon}
          active={page === item.id || (item.id === 'plugins' && page === 'gameAddon')}
          collapsed={collapsedNav} onClick={() => navigate(item.id)} />
      )}</nav>
      <div className="sidebar-bottom">
        <NavItem label="Settings" icon="settings" active={page === 'settings'}
          collapsed={collapsedNav} onClick={() => navigate('settings')} />
      </div>
    </aside>
    <div className="app-content">
      {isDesignPreview && <div className="preview-banner">Design preview — no hardware, capture or audio sessions are connected.</div>}
      <header className="app-topbar">
        {openPluginTabs.length > 0 ? <nav className="topbar-tabs" aria-label="Workspace tabs">
          <Button variant="ghost"
            className={`topbar-tab-main${page !== 'gameAddon' ? ' active' : ''}`}
            aria-label={`Workspace: ${mainTabLabel}`}
            aria-current={page !== 'gameAddon' ? 'page' : undefined}
            onClick={() => navigate(mainTabPage)}>
            <Icon name={mainTabIcon} size={15} />
            <span data-tab-label={mainTabLabel}>{mainTabLabel}</span>
          </Button>
          <span className="topbar-tabs-divider" aria-hidden="true" />
          {openPluginTabs.map(tab => {
            const title = getGameMeta(tab.gameId || tab.pluginId, tab.title).title;
            const isTabActive = page === 'gameAddon' && activeGameAddon?.pluginId === tab.pluginId;
            const isRunning = runningPluginId === tab.pluginId;
            return <div key={tab.pluginId} className={`topbar-tab${isTabActive ? ' active' : ''}`}>
              <Button variant="ghost" className="topbar-tab-button"
                aria-label={isRunning ? `${title} (Running)` : undefined}
                aria-current={isTabActive ? 'page' : undefined}
                onClick={() => void openPluginTab(tab)}>
                {isRunning && <span className="topbar-tab-dot" aria-hidden="true" />}
                <span className="topbar-tab-title" data-tab-label={title}>{title}</span>
              </Button>
              <Button variant="ghost" className="topbar-tab-close"
                aria-label={`Close ${title} tab`}
                onClick={() => closePluginTab(tab.pluginId)}>
                <Icon name="x" size={14} />
              </Button>
            </div>;
          })}
        </nav> : <div className="topbar-breadcrumb"><span>Studio</span>
          {page === 'gameAddon' && <><Icon name="chevronRight" size={15} /><span>Add-ons</span></>}
          <Icon name="chevronRight" size={15} /><strong>{currentLabel}</strong></div>}
        <div className="topbar-actions">
          <Button
            variant="ghost"
            className="icon-button"
            disabled={playerBusy}
            aria-label={playerLabel}
            title={playerLabel}
            onClick={() => void launchMediaPlayer()}
          >
            <Icon name={launchingPlayer ? 'loader' : 'player'} size={18} className={launchingPlayer ? 'spin' : ''} />
          </Button>
          <Button variant="ghost" className="icon-button sound-toggle"
            onClick={toggleSounds} aria-label={soundLabel} title={soundLabel}>
            <Icon name={muted ? 'muted' : 'volume'} size={18} />
          </Button>
          <NotificationCenter notifications={notifications} openSettings={() => { setSettingsTab('general'); navigate('settings'); }} />
          <Button variant="ghost" className="icon-button theme-toggle"
            onClick={() => saveTheme(theme === 'light' ? 'dark' : 'light')}
            aria-label={theme === 'light' ? 'Switch to dark mode' : 'Switch to light mode'}
            title={theme === 'light' ? 'Switch to dark mode' : 'Switch to light mode'}>
            <Icon name={theme === 'light' ? 'moon' : 'sun'} size={18} />
          </Button>
          <ProfileMenu account={account}
            openProfile={() => void invoke('app.openXboxProfile').catch(() => {})}
            openLibrary={() => navigate('library')}
            openConnection={() => {
              if (xbox?.direct) { navigate('vision'); return; }
              void invoke('vision.captureMode', { id: 'xbox' }).then(() => navigate('vision')).catch(() => {});
            }}
            signOut={async () => { await visionCommand('xboxSignOut'); reloadAccount(); }} />
        </div>
      </header>
      <span className="sr-only" role="status">{stopMessage}</span>
      <main className="app-main" id="main-content" aria-label={currentLabel} aria-busy={preparing && !openingError}><div className="content-width">
        {/* The home snapshot already contains capture status and the saved Xbox selection.
            Keep Capture mounted as the host refreshes the available sources. */}
        {preparing && (page !== 'vision' || openingError) ? openingError ? <Notice tone="danger">
          <p>{openingError}</p>
          <div className="row">
            <Button variant="primary" onClick={() => retryOpening(value => value + 1)}>Try again</Button>
            <Button variant="danger" aria-keyshortcuts="F9" onClick={() => void stopAll()}>Stop All</Button>
          </div>
        </Notice> : <p role="status">Opening {currentLabel}…</p> : <>
        {page === 'dashboard' && <DashboardPage state={state} status={{ controller: controllerStatus, voice: voiceStatus, vision: visionStatus, system: status.system || state.system }}
          command={invoke} navigate={navigate} onStopAll={() => void stopAll()} />}
        {page === 'controller' && <ControllerPage openSoundboard={() => navigate('voice', 'soundboard')} state={{ ...state.controller, directXbox: (status.vision?.xbox ?? state.vision?.xbox)?.direct }} status={controllerStatus} command={controllerCommand} />}
        {page === 'scripts' && <ScriptBuilderPage sounds={state.voice?.soundboard?.sounds} state={state.controller || {}} status={controllerStatus} command={controllerCommand} onOpenController={() => navigate('controller')} />}
        {page === 'vision' && <VisionPage state={state.vision || {}} status={visionStatus} command={visionCommand} captureWindow={captureWindow}
          openRecordingSettings={() => { setSettingsTab('recording'); navigate('settings'); }} />}
        {page === 'voice' && <VoicePage initialTab={voiceTab} state={state.voice || {}} status={voiceStatus} command={voiceCommand} openModels={openModels} openSpeechModels={openSpeechModels} openTranscriptionModels={openTranscriptionModels} />}
        {page === 'library' && <LibraryPage key={String(account?.signedIn)} command={visionCommand} pcCommand={pcLibraryCommand} openCapture={() => navigate('vision')} />}
        {page === 'plugins' && <PluginsPage
          uninstall={(id, version) => marketplaceCommand('uninstall', { id, version })}
          marketplace={state.marketplace || {}}
          themes={themes}
          installedPlugins={state.vision?.plugins || []}
          gameDescriptors={state.gamePlugins || []}
          workspaceDescriptors={workspacePlugins}
          controllerPacks={state.controller?.gamePacks || []}
          runningPluginId={runningPluginId}
          openGameAddon={addon => openPluginTab(addon)}
          openWorkspace={id => navigate(`workspace:${id}`)}
          openControllerPacks={() => navigate('controller')}
          openMarketplace={() => navigate('marketplace')} />}
        {page === 'marketplace' && <MarketplacePage state={state.marketplace || {}} installedPlugins={state.vision?.plugins || []} gameDescriptors={state.gamePlugins || []} workspaceDescriptors={workspacePlugins} command={marketplaceCommand} themes={themes}
          initialCategory={marketplaceCategory} modelCommand={modelCommand} openVoice={() => navigate('voice')}
          openGameAddon={addon => openPluginTab(addon)}
          openWorkspace={id => navigate(`workspace:${id}`)} />}
        {activeWorkspace && <WorkspacePluginPage descriptor={activeWorkspace} llmCommand={llmCommand} modelCommand={modelCommand}
          openMarketplaceCategory={openMarketplaceCategory} openSettings={openSettingsTab} />}
        {page === 'gameAddon' && activeGameAddon && <GameAddonPage state={state.vision || {}} status={visionStatus} command={visionCommand}
          controller={{ state: state.controller || {}, status: controllerStatus, command: controllerCommand }}
          addon={activeGameAddon} gameDescriptors={state.gamePlugins || []} captureWindow={captureWindow}
          onBack={() => navigate('plugins')}
          openMarketplace={() => navigate('marketplace')} />}
        {page === 'settings' && <SettingsPage state={{ ...state.settings, studioUpdate: state.studioUpdate, narrationStatus: status.narration, version: state.version, notifications: notifications.state, controller: state.controller, themes }}
          status={controllerStatus} command={appCommand} llmCommand={llmCommand} tab={settingsTab} onTab={setSettingsTab} openCapture={() => navigate('vision')} openThemes={openThemes}
          openLanguageModels={openLanguageModels}
          openSwitchNavigation={() => setNavigationRequest(value => value + 1)} />}
        </>}
      </div></main>
    </div>
    <SwitchNavigation controller={state.controller || {}} status={controllerStatus} command={controllerCommand}
      showLauncher={false} openRequest={navigationRequest} onError={reportError} />
    <NotificationToasts notifications={notifications} error={error} onDismissError={() => setError('')} />
    <DiscardDialog open={pendingPage !== null} onKeep={() => setPendingPage(null)} onDiscard={() => { if (pendingPage) applyPendingNavigation(pendingPage); setPendingPage(null); }} />
    <Modal open={closeRequested} onClose={() => { if (!closing) setCloseRequested(false); }} title="Close Studio and discard unsaved work?"
      description="There is a running recording, or edits that have not been saved. Closing saves a game recording up to this point. Keep editing to save the rest before you close."
      footer={<><Button variant="danger" busy={closing} onClick={async () => { setClosing(true); try { await appCommand('close', { discard: true }); } catch { setClosing(false); } }}>Close and discard</Button>
        <Button variant="primary" disabled={closing} onClick={() => setCloseRequested(false)}>Keep editing</Button></>} />
  </div></AnnouncementContext.Provider></GamePluginProvider>;
}

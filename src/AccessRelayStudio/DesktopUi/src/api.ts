export interface SystemStatus { cpuPercent?: number | null; memoryUsedBytes?: number | null; memoryTotalBytes?: number | null;
  gpuPercent?: number | null; vramUsedBytes?: number | null; vramTotalBytes?: number | null; gpuName?: string | null;
  appCpuPercent?: number | null; appMemoryBytes?: number | null; appPrivateBytes?: number | null; appThreadCount?: number | null;
  logicalProcessors?: number; sampledAtUtc?: string | null; samplesCollected?: number; isSampling?: boolean; error?: string | null;
  history?: { atUtc: string; cpuPercent?: number | null; gpuPercent?: number | null; appCpuPercent?: number | null }[] | null }
export interface StudioUpdateStatus {
  phase: 'waiting' | 'checking' | 'downloading' | 'ready' | 'current' | 'retry' | 'disabled' | 'paused' | 'local';
  message: string;
  version?: string;
  development?: boolean;
  localUpdating?: boolean;
  available?: { commit: string; count: number } | null;
  paused?: boolean;
  commit?: string;
}
export interface StudioState { addOnUpdates?: { count: number; key: string; name?: string | null } | null; studioUpdate?: StudioUpdateStatus; preparedPage?: string; version: string; themes?: import('./theme').InstalledTheme[]; controller: any; vision: any; voice: any; settings: any; marketplace?: any; gamePlugins?: import('./game-plugins/api').GameUiDescriptor[]; workspacePlugins?: import('./game-plugins/api').WorkspacePluginDescriptor[]; system?: SystemStatus; gameplayWindow?: { detached: boolean };
  library?: import('./pages/LibraryPage').LibrarySnapshot | null;
}
export interface StudioStatus { controller?: any; vision?: any; voice?: any; narration?: import('./narration').NarrationStatus; system?: SystemStatus; gameplayWindow?: { detached: boolean }; theme?: 'light' | 'dark' }
export type NotificationTone = 'info' | 'success' | 'warning' | 'danger';
export interface StudioNotification { id: string; source: string; sourceName: string; tone: NotificationTone; title?: string | null; message: string;
  atUtc: string; read: boolean; quiet: boolean; offersPage: boolean }
export type NotificationDelivery = 'player' | 'windows' | 'studioOnly';
export type NotificationPosition = 'topLeft' | 'topCenter' | 'topRight' | 'middleLeft' | 'center' | 'middleRight' | 'bottomLeft' | 'bottomCenter' | 'bottomRight';
export interface NotificationOverlay {
  fontSize: number; transparency: number; textColor: string | null; backgroundColor: string | null; position: NotificationPosition;
}
export interface NotificationState {
  items: StudioNotification[]; sources: { id: string; name: string; muted: boolean }[];
  delivery: NotificationDelivery; overlay?: NotificationOverlay;
}
type HostMessage = { type: 'snapshot'; state: StudioState } | { type: 'status'; status: StudioStatus }
  | { type: 'notifications'; notifications: NotificationState } | { type: 'closeRequested' } | { type: 'diagnosticsChanged' } | { type: 'recordingsChanged' } | { type: 'captionsChanged' }
  | { type: 'workspaceEvent'; pluginId: string; eventType: string; payload?: unknown }
  | { type: 'response'; id: string; ok: boolean; result?: any; error?: string };
const getWebView = () => window.chrome?.webview;
export const isDesignPreview = !getWebView() && import.meta.env.DEV;

export class DesktopBridge {
  private pending = new Map<string, { resolve: (value: any) => void; reject: (reason: Error) => void; timer: number }>();
  private listeners = new Set<(message: HostMessage) => void>();
  private attached = false;
  private onMessage = (event: MessageEvent) => {
    const message = event.data as HostMessage;
    if (!message || typeof message !== 'object') return;
    if (message.type === 'response') {
      const pending = this.pending.get(message.id);
      if (!pending) return;
      window.clearTimeout(pending.timer); this.pending.delete(message.id);
      if (message.ok) pending.resolve(message.result); else pending.reject(new Error(message.error || 'The action could not be completed.'));
    } else if (message.type === 'snapshot' || message.type === 'status' || message.type === 'notifications' || message.type === 'closeRequested' || message.type === 'diagnosticsChanged' || message.type === 'recordingsChanged' || message.type === 'captionsChanged' || message.type === 'workspaceEvent') this.listeners.forEach(listener => listener(message));
  };
  subscribe(listener: (message: HostMessage) => void) {
    this.listeners.add(listener);
    if (!this.attached && getWebView()) { getWebView()!.addEventListener('message', this.onMessage); this.attached = true; }
    return () => { this.listeners.delete(listener); };
  }
  async command(method: string, params: any = {}, files?: File[]): Promise<any> {
    const webview = getWebView();
    if (!webview) {
      if (!isDesignPreview) throw new Error('The desktop connection is unavailable. Close this window and reopen AccessRelay Studio.');
      const result = await previewCommand(method, params);
      if (method.startsWith('app.notifications.')) {
        if (method !== 'app.notifications.load') this.listeners.forEach(listener => listener({ type: 'notifications', notifications: structuredClone(previewNotifications) }));
        return result;
      }
      if (method !== 'app.bootstrap' && method !== 'app.firstFrame' && !method.startsWith('app.diagnostics.') && !method.startsWith('app.recordings.')
        && !['app.narration.speak', 'app.narration.interrupt', 'app.narration.choices'].includes(method))
        this.listeners.forEach(listener => listener({ type: 'snapshot', state: structuredClone(previewState) }));
      return result;
    }
    if (!this.attached) { webview.addEventListener('message', this.onMessage); this.attached = true; }
    const id = crypto.randomUUID();
    return new Promise((resolve, reject) => {
      // CPU separation of up to an hour of recordings can outlast the normal command timeout.
      const timeout = (method.startsWith('voice.dataset') || method === 'voice.soundFetch') ? 2 * 60 * 60_000
        : method === 'app.poseBenchmark' || method === 'app.poseSelectionSet' || method === 'app.objectImport' || method === 'app.objectBenchmark' ? 25 * 60_000
        : method === 'voice.clipPlay' && params?.isolateDialogue ? 15 * 60_000 : 180_000;
      const timer = window.setTimeout(() => { this.pending.delete(id); reject(new Error('This action is taking too long. Check its status before trying again.')); }, timeout);
      this.pending.set(id, { resolve, reject, timer });
      try {
        const message = { protocol: 1, id, method, params };
        if (!files) webview.postMessage(message);
        else if (webview.postMessageWithAdditionalObjects) webview.postMessageWithAdditionalObjects(message, files);
        else throw new Error('Update Microsoft Edge WebView2 to drop files here, or choose Browse files.');
      }
      catch (error) { window.clearTimeout(timer); this.pending.delete(id); reject(error); }
    });
  }
  dispose() {
    if (this.attached) getWebView()?.removeEventListener('message', this.onMessage);
    this.pending.forEach(item => { window.clearTimeout(item.timer); item.reject(new Error('The desktop window closed.')); });
    this.pending.clear(); this.listeners.clear(); this.attached = false;
  }
}
export const desktop = new DesktopBridge();

export const previewFolders: import('./hooks/useRecordingFolders').RecordingFoldersState = { hold: null, folders: { recordings: null, diagnostics: null }, moves: [] };
const controls = [
  ['a', 'A button'], ['b', 'B button'], ['x', 'X button'], ['y', 'Y button'], ['leftBumper', 'Left bumper'],
  ['rightBumper', 'Right bumper'], ['leftTrigger', 'Left trigger'], ['rightTrigger', 'Right trigger'],
  ['leftStick', 'Left stick click'], ['rightStick', 'Right stick click'], ['dPadUp', 'D-pad up'],
  ['dPadDown', 'D-pad down'], ['dPadLeft', 'D-pad left'], ['dPadRight', 'D-pad right'],
  ['menu', 'Menu'], ['view', 'View'], ['smallLeft', 'Small left paddle'], ['smallRight', 'Small right paddle'],
  ['largeLeft', 'Large left paddle'], ['largeRight', 'Large right paddle']
].map(([id, label]) => ({ id, label }));
const scripts = [{ id: 'passthrough', label: 'Normal input' }, { id: 'lua', label: 'Lua script' }];
const profileId = '420113cb-0585-4a35-af51-0425196c008f';
const disconnected = { connected: false, deviceName: 'No controller selected', input: {}, output: {}, outputActive: false,
  scriptsEnabled: false, outputStatus: 'Virtual controller is off', recording: { isRecording: false, hasInput: false, elapsedMs: 0, pending: null },
  meanPollMs: null, p95PollMs: null, p99PollMs: null };
export const previewState: StudioState = {
  version: 'Desktop design preview',
  controller: {
    profiles: [{ id: profileId, name: 'Everyday setup' }],
    activeProfile: { id: profileId, name: 'Everyday setup',
      bindings: controls.map(control => ({ control: control.id, label: control.label, script: 'passthrough', enabled: true, consume: false })),
      luaScripts: []
    },
    devices: [], selectedDeviceId: '', deadzone: { leftPercent: 5, rightPercent: 5 }, controls, scripts,
    recordingChannels: [['rightStick', 'Right stick'], ['leftStick', 'Left stick'], ['buttons', 'Buttons'], ['leftTrigger', 'Left trigger'], ['rightTrigger', 'Right trigger']].map(([id, label]) => ({ id, label })),
    driverAvailable: true, profileDirectory: 'Local profile storage', status: disconnected
  },
  vision: { plugins: [], selectedPluginId: '', sources: [], profiles: [], models: [], selectedProfileId: null,
    selectedSource: null, settings: {}, status: { running: false, message: 'Choose your Remote Play window to begin.', gameRecording: { available: false, current: null } } },
  voice: { devices: { microphones: [], outputs: [] }, models: [], profiles: [], selectedProfileId: null, selectedModelId: null,
    microphoneId: '', outputId: '', destination: 'xbox', settings: { preset: 'clean', pitchSemitones: 0, gainDb: 0, muted: false },
    musicRemovalAvailable: true, profileDirectory: 'Local voice profile storage', clip: null,
    speech: { models: [{ id: 'speaker', name: 'Example speaker', ownVoice: true, savedVoices: true, needsWords: false, clip: { min: 3, max: 10, uses: null, text: '3 to 10 seconds recommended.' } }], modelId: null, profileId: null, destination: 'headphones', maxText: 1000, canTranscribe: false, transcripts: [] },
    dataset: { analysisId: '', maxMinutes: 60, referenceMs: 30_000, trainingMs: 600_000, maxTrainingMs: 1_800_000, recordings: [], pieces: null },
    training: { installed: false, minimumMs: 60_000, goalMs: 600_000, gpu: { supported: true, name: 'Example GPU', reason: null } },
    status: { isRunning: false, isStarting: false, busy: false, message: 'Voice processing is off.', inputPeak: 0, outputPeak: 0, bufferedMilliseconds: 0 } },
  settings: { driverAvailable: true, profileDirectory: 'Local profile storage', appDirectory: 'Installed application folder', platform: 'Windows x64', resourceMonitoringEnabled: true,
    streamOverlay: { enabled: true, roundTrip: true, jitter: true, packetLoss: true, packetsLost: false, jitterBuffer: false,
      resolution: true, fps: true, bitrate: true, decode: false, framesDropped: false, codec: false, decoder: false } }
};
const gigabyte = 2 ** 30;
const previewModel = (id: string, name: string, bytes: number, summary: string, fit = { level: 'good', reason: 'Needs about 0.7 GB of your 12 GB of video memory.' }) =>
  ({ id, name, summary, purpose: 'Live voice', license: 'MIT', repository: 'example/voice-models', file: id + '.gguf', bytes, installed: false, removable: false, testable: false, fit, published: '2026-07-30', original: true, clip: null as string | null, speed: null as any });
export const previewModelState = {
  hardware: { gpuName: 'Example GPU', gpuBytes: 12 * gigabyte, memoryBytes: 32 * gigabyte, freeDiskBytes: 210 * gigabyte, hasVulkan: true },
  families: [{ name: 'MeanVC2', purpose: 'Live voice' }, { name: 'MioCodec', purpose: 'Live voice' }, { name: 'Example speech', purpose: 'Text to speech' }, { name: 'Example writer', purpose: 'Speech to text' }, { name: 'GGUF (llama.cpp)', purpose: 'Language model' }],
  models: [
    previewModel('voice-small', 'Example voice (4-bit)', 342_368_032, 'Changes your live voice to match a saved voice. The smallest option.'),
    previewModel('voice-full', 'Example voice (Full precision)', 1_629_326_784, 'The same voice model without compression.',
      { level: 'tight', reason: 'Needs about 2.2 GB of video memory, which leaves little for the stream and Vision.' }),
    { ...previewModel('speech-small', 'Example speech (8-bit)', 193_343_328, 'Says what you type, in its own voice or a saved one.'), purpose: 'Text to speech', published: '2026-04-02', clip: '5 to 20 seconds recommended. The model uses up to 10 seconds of it.' },
    { ...previewModel('speech-large', 'Example speech large (8-bit)', 2_955_007_488, 'Says what you type with 48 kHz sound.'), purpose: 'Text to speech', published: '2026-10-19', clip: 'The maker doesn’t recommend a length.' },
    { ...previewModel('writer', 'Example writer (8-bit)', 60_409_088, 'Writes down the words in your saved voices’ clips.',
      { level: 'good', reason: 'Runs on your processor, only while it writes down a clip.' }), purpose: 'Speech to text', published: '2026-01-06' },
    { ...previewModel('dolphin-preview', 'Dolphin 3.0 Llama 3.1 8B (4-bit, Uncensored)', 4_920_749_472, 'Uncensored local assistant model for coding and development.',
      { level: 'good', reason: 'Fits fully in your 12 GB of video memory (~6.3 GB needed).' }), purpose: 'Language model', published: '2024-12-29' }
  ],
  job: null as any
};
function previewModels(action: string, args: any) {
  const state = previewModelState, model = state.models.find(item => item.id === args.id);
  if (action === 'search') return { more: false, results: [
    { id: 'example/popular-voice', downloads: 48210, license: 'apache-2.0', gated: false, created: '2025-11-02', updated: '2026-08-14', support: { state: 'no', reason: 'Its files are in Safetensors format. Studio needs GGUF files made for audio.cpp.' } },
    { id: 'example/meanvc2-voices', downloads: 312, license: 'mit', gated: false, created: '2026-09-20', updated: '2026-09-20', support: { state: 'yes', reason: '' } }
  ].map(item => args.site === 'modelscope' ? { ...item, id: item.id.replace('example', 'example-studio') } : item).filter(item => item.id.includes(String(args.query).toLowerCase())) };
  if (action === 'details') return { details: args.repositories.map((id: string) => ({ id,
    description: 'An example description, taken from the first paragraph of the publisher’s own page.',
    scan: args.site === 'modelscope' ? { state: 'none', issues: [] } : { state: 'done', issues: id.endsWith('popular-voice') ? [{ path: 'voice.pth', level: 'unsafe' }] : [] } })) };
  if (action === 'files') return { truncated: false, model: { id: args.repository, downloads: 312, license: 'mit', gated: false, support: { state: 'yes', reason: '' } }, files: [
    { id: 'meanvc2-shared', name: 'meanvc2-shared', file: 'models/meanvc2-shared.gguf', bytes: 342_368_032, installed: false, fit: state.models[0].fit }
  ] };
  if (action === 'sourceOpen') throw new Error('Open model websites from the installed app.');
  if (action === 'install' && model) state.job = { id: model.id, name: model.name, stage: 'model', bytes: 0, total: model.bytes, running: true };
  if (action === 'test' && model) model.speed = { typicalMs: 38, slowMs: 52, verdict: 'good' };
  if (action === 'remove' && model) Object.assign(model, { installed: false, removable: false, testable: false, speed: null });
  if (action === 'cancel') state.job = null;
  if (action === 'load' && state.job) {
    state.job.bytes = Math.min(state.job.total, state.job.bytes + state.job.total / 4);
    if (state.job.bytes === state.job.total) {
      const done = state.models.find(item => item.id === state.job.id)!;
      Object.assign(done, { installed: true, removable: true, testable: done.purpose === 'Live voice' }); state.job = null;
    }
  }
  return structuredClone(state);
}
export const previewNotifications: NotificationState = { delivery: 'player',
  sources: [{ id: 'example', name: 'Example game', muted: false }],
  items: [
    { id: 'preview-2', source: 'example', sourceName: 'Example game', tone: 'warning', title: 'Calibration needed', message: 'The video size changed, so the saved regions no longer match.',
      atUtc: new Date(Date.now() - 4 * 60_000).toISOString(), read: false, quiet: false, offersPage: true },
    { id: 'preview-1', source: 'studio', sourceName: 'Studio', tone: 'danger', message: 'The recording folder is unavailable.',
      atUtc: new Date(Date.now() - 3 * 3_600_000).toISOString(), read: true, quiet: true, offersPage: false }
  ] };
function previewNotification(action: string, args: any) {
  const state = previewNotifications;
  if (action === 'load') return structuredClone(state);
  if (action === 'read') state.items.forEach(item => { if (!args.id || item.id === args.id) item.read = true; });
  if (action === 'dismiss') state.items = state.items.filter(item => item.id !== args.id);
  if (action === 'clear') state.items = [];
  if (action === 'delivery') state.delivery = args.delivery;
  if (action === 'overlay') state.overlay = structuredClone(args);
  if (action === 'mute') state.sources.forEach(source => { if (source.id === args.source) source.muted = args.muted; });
  if (action === 'post') state.items.unshift({ id: crypto.randomUUID(), source: args.source ?? 'studio', sourceName: args.source ?? 'Studio', tone: args.tone, title: args.title,
    message: args.message, atUtc: new Date().toISOString(), read: !!args.quiet, quiet: !!args.quiet, offersPage: !!args.offersPage });
  return null;
}
const previewCaptions = {
  enabled: false, version: 1, status: 'Off', lines: [], speakers: [],
  settings: {
    loopback: false, speechModel: '', language: 'auto', recognition: true, speakerModel: '',
    visual: 'game', region: { left: 0, top: .62, width: .34, height: .34 }, self: 'suppress',
    lead: 250, lag: 250, hold: 650, threshold: 68, margin: 10, announce: false, requireIndicator: false,
    font: 'Segoe UI', size: 24, bold: true, outline: false, accents: false, ink: 'White', background: 'Black',
    textOpacity: 100, opacity: 85, lines: 3, fade: 6, position: 'bottom', x: 50, y: 80
  }
};
let keepPreviewReports = false;
async function previewCommand(method: string, args: any): Promise<any> {
  await new Promise(resolve => setTimeout(resolve, 80));
  const controller = previewState.controller;
  const voice = previewState.voice;
  const action = method.split('.')[1];
  if (method === 'app.bootstrap') return structuredClone(previewState);
  if (method.startsWith('captions.')) {
    if (action === 'models') return { speech: [{ id: 'local', name: 'Example speech model' }], speakers: [] };
    if (action === 'import') return null;
    if (action === 'configure') previewCaptions.settings = args;
    if (action === 'enable') {
      previewCaptions.enabled = args.enabled;
      previewCaptions.status = args.enabled ? 'Preview only' : 'Off';
    }
    previewCaptions.version++;
    return structuredClone(previewCaptions);
  }
  if (method.startsWith('app.notifications.')) return previewNotification(method.slice(18), args);
  if (method === 'app.narration.choices') return { voices: [{ id: 'windows', label: 'Windows default' }], packInstalled: false, profilesInstalled: false };
  if (method === 'app.narration.configure') {
    const paused = previewState.settings.narration?.status?.state === 'paused';
    previewState.settings.narration = { settings: args, status: { state: args.mode === 'off' ? 'off' : paused ? 'paused' : 'idle' } };
    return structuredClone(previewState.settings.narration);
  }
  if (method.startsWith('app.narration.')) {
    if (previewState.settings.narration && ['app.narration.pause', 'app.narration.resume'].includes(method))
      previewState.settings.narration.status = { state: method.endsWith('pause') ? 'paused' : 'idle' };
    return null;
  }
  if (method === 'app.stopAll' && previewState.settings.narration && previewState.settings.narration.settings.mode !== 'off') {
    previewState.settings.narration.status = { state: 'paused' };
    return { message: 'Processing stopped. Narration is paused.' };
  }
  if (method === 'app.compareWithMain') return { state: 'unknown', missing: [] };
  if (method === 'app.page' || method === 'app.firstFrame' || method === 'app.diagnostics.dismiss') return null;
  if (method === 'app.diagnostics.retention' || method === 'app.diagnostics.state') {
    if (method === 'app.diagnostics.retention') keepPreviewReports = args.enabled === true;
    return { enabled: keepPreviewReports, performance: false, failure: false, simulated: true };
  }
  if (method === 'app.diagnostics.preview') return {
    id: 'preview', recipient: 'support@example.invalid',
    json: JSON.stringify({ schema: 2, kind: 'manual', studioVersion: 'local', firstFrameMs: 1740, interfaceFailures: 0 }, null, 2)
  };
  if (method === 'app.draftState') return null;
  if (method === 'app.themeSet') return null;
  if (method === 'app.resourceMonitoringSet') { previewState.settings.resourceMonitoringEnabled = args.enabled === true; return null; }
  if (method === 'app.streamOverlaySet') { previewState.settings.streamOverlay = { ...args }; return previewState.settings.streamOverlay; }
  if (method.startsWith('app.assistant')) {
    const assistant = previewState.settings.assistant ||= { access: { enabled: false, drafts: false, offline: false }, bridgeAvailable: false,
      drafts: [], jobs: [], canUndo: false, registration: { inputs: [], interpreterRegistered: false, workspaceRegistered: false }, clientConfiguration: 'Design preview — no MCP server is running.' };
    if (action === 'assistantState') return structuredClone(assistant);
    if (action === 'assistantConfigure') {
      if (args.enabled && !assistant.bridgeAvailable) throw new Error('Enable assistant access in the installed app.');
      assistant.access = { ...args, expiresAtUtc: args.enabled ? new Date(Date.now() + args.minutes * 60000).toISOString() : null };
      assistant.drafts = []; assistant.settingDrafts = []; return structuredClone(assistant);
    }
    if (action === 'assistantReview') {
      const draft = assistant.drafts.find((item: any) => item.id === args.id);
      if (!draft) throw new Error('This draft is unavailable.');
      return { view: draft, original: structuredClone(controller.activeProfile), proposed: draft.proposed,
        warning: 'Preview fixture only. Rehearsal covers specified synthetic events, not hardware or general safety.' };
    }
    if (action === 'assistantApply') {
      const setting = assistant.settingDrafts?.find((item: any) => item.id === args.id);
      if (setting) {
        assistant.settingDrafts = assistant.settingDrafts.filter((item: any) => item !== setting);
        assistant.lastSettings = setting; assistant.canUndo = true; return structuredClone(assistant);
      }
      const draft = assistant.drafts.find((item: any) => item.id === args.id);
      if (!draft) throw new Error('This draft is unavailable.');
      assistant.original = structuredClone(controller.activeProfile); Object.assign(controller.activeProfile, draft.proposed);
      assistant.drafts = []; assistant.canUndo = true; return structuredClone(assistant);
    }
    if (action === 'assistantUndo' && assistant.lastSettings) { assistant.lastSettings = null; assistant.canUndo = false; return structuredClone(assistant); }
    if (action === 'assistantUndo') { Object.assign(controller.activeProfile, assistant.original); assistant.canUndo = false; return structuredClone(assistant); }
    if (action === 'assistantDiscard') { assistant.drafts = assistant.drafts.filter((item: any) => item.id !== args.id); assistant.settingDrafts = assistant.settingDrafts?.filter((item: any) => item.id !== args.id); return structuredClone(assistant); }
    throw new Error('Register local files and run jobs in the installed desktop app.');
  }
  if (method.startsWith('app.models.')) return previewModels(method.slice(11), args);
  if (method.startsWith('app.llm.')) return { activeProviderId: 'local-gguf', providers: [{ id: 'local-gguf', name: 'Local GGUF model (llama.cpp)', kind: 'localGguf', baseUrl: '', model: '', localModelId: '', contextLength: 8192, gpuLayers: -1, idleUnloadMinutes: 10, hasApiKey: false, apiKeyHint: '', isActive: true, available: false, statusMessage: 'Install a language model from Marketplace → Language models.' }], localModels: [], engineInstalled: false };
  if (method.startsWith('app.recordings.')) {
    if (method === 'app.recordings.folder') previewFolders.folders = { ...previewFolders.folders, [args.kind]: `R:\\AccessRelay Studio\\${args.kind === 'recordings' ? 'Recordings' : 'Diagnostics'}` };
    if (method === 'app.recordings.folderClear') previewFolders.folders = { ...previewFolders.folders, [args.kind]: null };
    return structuredClone(previewFolders);
  }
  if (method === 'vision.diagnosticList') return structuredClone(previewState.vision.diagnosticRecordings ?? { folder: 'Diagnostics', freeBytes: null, totalBytes: 0, recordings: [] });
  if (method === 'vision.gameRecordList') return structuredClone(previewState.vision.recordings ?? { folder: 'Videos', freeBytes: null, reservedBytes: 5 * 2 ** 30, totalBytes: 0, recordings: [] });
  if (method === 'vision.accountLoad') return structuredClone(previewState.vision.account ?? { signedIn: false });
  if (method === 'app.library.load') return structuredClone(previewState.vision.pcLibrary ?? { folders: [], games: [] });
  if (method === 'vision.libraryLoad') return structuredClone(previewState.vision.library ?? { signedIn: false });
  if (method.startsWith('controller.')) {
    if (action === 'profileCreate' || action === 'profileDuplicate') {
      const id = crypto.randomUUID(), name = args.name || 'New setup';
      controller.profiles.push({ id, name }); controller.activeProfile = { ...structuredClone(controller.activeProfile), id, name };
    } else if (action === 'profileSelect') {
      const profile = controller.profiles.find((item: any) => item.id === args.id);
      if (!profile) throw new Error('That setup is unavailable.');
      controller.activeProfile = { ...structuredClone(controller.activeProfile), ...profile };
    } else if (action === 'profileRename') {
      controller.activeProfile.name = args.name; controller.profiles.find((profile: any) => profile.id === controller.activeProfile.id).name = args.name;
    } else if (action === 'bindingSave') {
      const index = controller.activeProfile.bindings.findIndex((binding: any) => binding.control === args.control);
      controller.activeProfile.bindings[index] = { ...controller.activeProfile.bindings[index], ...args };
    } else if (action === 'navigationSet') {
      if (args.enabled) throw new Error('Controller switches need the installed app. Choose keyboard switches for the design preview.');
    } else if (action === 'autoConnectSet') {
      (controller as any).autoConnect = args.enabled;
    } else if (action === 'stickySave') controller.activeProfile.stickyControls = args.controls;
    else if (action === 'smoothingSave') controller.activeProfile.smoothing = args.settings;
    else if (action === 'feedbackSave') controller.feedback = args.settings;
    else if (action === 'gameSwitchDetect') throw new Error('Detect a switch in the installed desktop app.');
    else if (action === 'gameSwitchSave') controller.gameSwitches = args.settings;
    else if (action === 'coPilotSave') controller.coPilot = args.settings;
    else if (action === 'packCreateSetup') {
      const pack = controller.gamePacks?.find((item: any) => item.key === args.key);
      if (!pack) throw new Error('Choose a preview pack.');
      const id = crypto.randomUUID(); controller.profiles.push({ id, name: pack.manifest.name });
      controller.activeProfile = { ...controller.activeProfile, id, name: pack.manifest.name, gamePack: { id: pack.manifest.id, version: pack.manifest.version, manifestSha256: pack.manifestSha256, tuning: args.values } };
      return { message: 'Preview setup created. No scripts or devices are running.' };
    }
    else if (action === 'packTune') controller.activeProfile.gamePack.tuning = args.values;
    else if (action === 'packImport' || action === 'packModelImport') throw new Error('Import game packs and models in the installed desktop app.');
    else if (action === 'feedbackTest') return { queued: false, message: 'Design preview only. Run the installed app to hear or feel feedback.' };
    else if (action === 'deadzoneSave') controller.deadzone = args;
    else if (action === 'luaValidate') return { valid: true, message: 'Design preview only. Run the desktop app to validate Lua.' };
    else if (action === 'luaGet') return controller.activeProfile.luaScripts.find((script: any) => script.id === args.id);
    else if (action === 'luaSave') {
      const script = { ...args.script, id: args.script.id || crypto.randomUUID() };
      controller.activeProfile.luaScripts = [...controller.activeProfile.luaScripts.filter((item: any) => item.id !== script.id), script];
      return script;
    } else if (action === 'luaDelete') controller.activeProfile.luaScripts = controller.activeProfile.luaScripts.filter((item: any) => item.id !== args.id);
    else if (action === 'luaNew') return { id: crypto.randomUUID(), name: 'Controller script', source: 'output.button("A", true)\nwait(80)\noutput.button("A", false)' };
    else if (['outputStart', 'scriptsSet', 'recordStart', 'deviceSelect', 'trainerStart', 'trainerConvert', 'trainerTune', 'trainerAssign'].includes(action)) throw new Error('This is a design preview. Device actions are available in the installed desktop app.');
    return null;
  }
  if (method === 'voice.commandsSave') { voice.commands = { ...voice.commands, settings: args.settings }; return null; }
  if (method === 'voice.commandsStop') return null;
  if (method === 'vision.pluginSelect') { previewState.vision.selectedPluginId = args.id; return null; }
  if (method.startsWith('app.')) throw new Error('This is a design preview. System actions are available in the installed desktop app.');
  throw new Error('This is a design preview. Capture and audio actions are available in the installed desktop app.');
}

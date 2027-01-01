import { useEffect, useRef, useState } from 'react';
import { gameGroupTitle, getGameMeta, type GameCardDescriptor } from '../games';
import { GameCover } from '../components/GameCover';
import {
  Badge, Button, Card, Checkbox, Disclosure, EmptyState, Field, Icon, Input, MarketplaceCard, MarketplaceDetails, Modal, Notice, SectionHeader, Select, SelectOption,
} from '../ui';
import { ThemePicture, UseThemeButton } from '../components/ThemePicture';
import type { InstalledTheme } from '../theme';
import { ModelsPanel, type ModelGroup } from './ModelsPanel';
import { ReleaseNotes } from './settings/ChangeLog';
import { postNotification } from '../NotificationCenter';
import { audioPageName } from '../pageNames';

type ReleaseNote = {
  version: string;
  date?: string;
  notes: string;
};

type Entry = {
  id: string;
  name: string;
  description: string;
  author: string;
  version: string;
  kind: 'script' | 'plugin' | 'controller-profile' | 'training-plugin' | 'theme';
  gameId?: string;
  gameName?: string;
  license: string;
  tags: string[];
  installed: boolean;
  installedVersion?: string | null;
  updateAvailable?: boolean;
  manifestSha256?: string;
  coverUrl?: string | null;
  trainingPluginId?: string;
  nativeCode?: boolean;
  localOnly?: boolean;
  suppliesAudio?: boolean;
  prerequisites?: string[];
  changelog?: ReleaseNote[];
  updateChangelog?: ReleaseNote[];
};

const formatReleaseDate = (date: string) => new Date(date + 'T00:00:00').toLocaleDateString(undefined, { dateStyle: 'medium' });

function updateNotesFor(entry: Entry): ReleaseNote[] {
  if (entry.updateChangelog?.length) return entry.updateChangelog;
  const matching = entry.changelog?.filter(note => note.version === entry.version);
  return matching?.length ? matching : [];
}

function UpdateChangelog({ notes }: { notes: ReleaseNote[] }) {
  if (!notes.length) return null;
  return (
    <Disclosure title="Changelog" meta={notes.length === 1 ? `v${notes[0].version}` : `${notes.length} releases`} defaultOpen>
      <div className="stack-sm">
        {notes.map(note => (
          <div key={note.version} className="stack-sm">
            {(notes.length > 1 || note.date) && (
              <p className="subtle"><strong>v{note.version}</strong>{note.date ? ' · ' + formatReleaseDate(note.date) : ''}</p>
            )}
            <ReleaseNotes text={note.notes} />
          </div>
        ))}
      </div>
    </Disclosure>
  );
}

const filterKinds: Record<Entry['kind'], string> = {
  script: 'Game scripts',
  'controller-profile': 'Controller packs',
  plugin: 'Add-ons',
  'training-plugin': 'Vision add-ons',
  theme: 'Themes',
};

const modelKinds: Record<ModelGroup, string> = { voice: 'voice-models', speech: 'speech-models', transcription: 'transcription-models', llm: 'llm-models' };

const offerKey = (entry: Entry) => [entry.id, entry.version, entry.manifestSha256].join('@');
const selection = ({ id, version, manifestSha256 }: Entry) => ({ id, version, manifestSha256 });

function resolveMissingPrerequisites(target: Entry, allEntries: Entry[]): Entry[] {
  const byId = new Map(allEntries.map(item => [item.id, item]));
  const result: Entry[] = [];
  const visiting = new Set<string>();
  const visited = new Set<string>();
  function visit(current: Entry) {
    if (visited.has(current.id) || visiting.has(current.id)) return;
    visiting.add(current.id);
    for (const reqId of current.prerequisites ?? []) {
      const req = byId.get(reqId);
      if (req && !req.installed) {
        visit(req);
        if (!result.some(item => item.id === req.id)) result.push(req);
      }
    }
    visiting.delete(current.id);
    visited.add(current.id);
  }
  visit(target);
  return result;
}

export function MarketplacePage({
  state,
  installedPlugins = [],
  gameDescriptors = [],
  command,
  openGameAddon,
  initialCategory = 'all',
  modelCommand,
  openVoice,
  themes = [],
  workspaceDescriptors = [],
  openWorkspace,
}: {
  state: any;
  installedPlugins?: { id: string; name?: string }[];
  gameDescriptors?: GameCardDescriptor[];
  command: (action: string, args?: any) => Promise<any>;
  openGameAddon?: (addon: { gameId: string; pluginId: string; title: string }) => Promise<any>;
  themes?: InstalledTheme[];
  initialCategory?: 'all' | 'theme' | 'voice-models' | 'speech-models' | 'transcription-models' | 'llm-models';
  modelCommand?: (action: string, args?: any) => Promise<any>;
  openVoice?: () => void;
  workspaceDescriptors?: { id: string; packageId: string; name: string; version: string; coverUrl?: string | null; sidebarPage: { id: string; label: string; icon: string } }[];
  openWorkspace?: (sidebarPageId: string) => void;
}) {
  const [catalog, setCatalog] = useState(state);
  const [showInstalled, setShowInstalled] = useState(true);
  const [query, setQuery] = useState('');
  const [kind, setKind] = useState<string>(initialCategory);
  const [modelMatches, setModelMatches] = useState(0);
  const [game, setGame] = useState('all');
  const [busy, setBusy] = useState('');
  const requested = useRef(false);
  const lastStatusMessage = useRef('');
  const [selected, setSelected] = useState<string[]>([]);
  const [progress, setProgress] = useState('');
  const [pendingInstall, setPendingInstall] = useState<{ entry: Entry; missing: Entry[] } | null>(null);
  const updates = (catalog?.entries ?? []).filter((entry: Entry) => entry.installed && entry.updateAvailable) as Entry[];
  const singleUpdate = updates.length === 1 ? updates[0] : null;
  const chosen = updates.filter(entry => selected.includes(offerKey(entry)));

  useEffect(() => {
    const statusMessage = typeof catalog?.statusMessage === 'string' ? catalog.statusMessage.trim() : '';
    if (statusMessage && statusMessage !== lastStatusMessage.current) {
      lastStatusMessage.current = statusMessage;
      postNotification(statusMessage, { tone: 'success', title: 'Marketplace' });
    }
  }, [catalog?.statusMessage]);

  // Capture the reviewed set. A refresh cannot silently substitute a different manifest.
  async function updateSelected() {
    if (busy || !chosen.length) return;
    setBusy('updates');
    const updated: string[] = [], failures: string[] = [];
    try {
      for (const [index, entry] of chosen.entries()) {
        setProgress('Updating ' + entry.name + ' (' + (index + 1) + ' of ' + chosen.length + ')…');
        try {
          const result = await command('install', selection(entry));
          if (result?.entries) setCatalog(result);
          updated.push(entry.name);
          setSelected(current => current.filter(key => key !== offerKey(entry)));
        } catch (reason) {
          failures.push(entry.name + ' — ' + (reason instanceof Error ? reason.message : String(reason)));
        }
      }
      if (updated.length) postNotification('Updated ' + updated.join(', ') + '.', { tone: 'success', title: 'Marketplace' });
      if (failures.length) postNotification('Could not update ' + failures.join('. '), { tone: 'danger', title: 'Marketplace' });
    } finally {
      setBusy(''); setProgress('');
    }
  }

  useEffect(() => {
    if (state?.loaded || state?.retryPending) setCatalog(state);
  }, [state]);

  const openSource = (entry?: Entry) => {
    void command('sourceOpen', entry ? { id: entry.id, version: entry.version } : {})
      .catch(reason => postNotification(String(reason), { tone: 'danger', title: 'Marketplace' }));
  };

  async function run(action: string, args?: any) {
    setBusy(action === 'install' ? args.id : action);
    try {
      const result = await command(action, args);
      if (result?.entries) setCatalog(result);
      if (action === 'install') {
        const entry = result?.entries?.find((item: Entry) => item.id === args.id);
        const prereqNames = Array.isArray(args.prerequisites) && args.prerequisites.length
          ? args.prerequisites.map((req: { id: string }) => result?.entries?.find((item: Entry) => item.id === req.id)?.name ?? req.id)
          : [];
        if (prereqNames.length) {
          postNotification('Installed ' + [...prereqNames, entry?.name ?? args.id].join(', ') + '. Open Controls → Add-ons or the Add-ons page to use it.', { tone: 'success', title: 'Marketplace' });
        } else {
          postNotification(updates.some(item => item.id === args.id) ? 'Updated ' + (entry?.name ?? args.id) + '.' : entry?.kind === 'training-plugin'
            ? 'Add-on installed. Open it from Add-ons or the game card below.'
            : entry?.suppliesAudio ? `Installed. Create a voice in ${audioPageName} to use it.`
            : entry?.kind === 'theme' ? 'Theme installed. Choose Use theme to switch to it.'
            : 'Package installed. Open Controls → Add-ons or the Add-ons page to use it.', { tone: 'success', title: 'Marketplace' });
        }
      }
    } catch (reason) {
      postNotification(reason instanceof Error ? reason.message : String(reason), { tone: 'danger', title: 'Marketplace' });
    } finally {
      setBusy('');
    }
  }

  async function launchGame(gameId: string, pluginId: string, title: string) {
    if (!openGameAddon) return;
    setBusy(`open:${gameId}`);
    try { await openGameAddon({ gameId, pluginId, title }); }
    catch (reason) { postNotification(reason instanceof Error ? reason.message : String(reason), { tone: 'danger', title: 'Marketplace' }); }
    finally { setBusy(''); }
  }

  useEffect(() => {
    if (!requested.current && !state?.loaded) {
      requested.current = true;
      void run('refresh');
    }
  }, []);

  // The host only exposes descriptors from validated, active implementations.
  // A pending, unavailable or incomplete remote listing must not hide those games.
  const allEntries: Entry[] = [...(catalog?.entries ?? [])];
  for (const descriptor of gameDescriptors) {
    const plugin = installedPlugins.find(item => item.id === descriptor.id);
    if (!plugin || !descriptor.packageId || !descriptor.version || allEntries.some(entry => entry.id === descriptor.packageId)) continue;
    allEntries.push({
      id: descriptor.packageId, gameId: plugin.id, gameName: descriptor.gameName, trainingPluginId: plugin.id,
      name: plugin.name || getGameMeta(plugin.id).title, kind: 'training-plugin', version: descriptor.version,
      installed: true, installedVersion: descriptor.version, localOnly: true, coverUrl: descriptor.coverUrl,
      description: 'Installed on this PC', tags: [], author: '', license: '',
    });
  }

  const entryGameKey = (entry: Entry) => entry.gameName || entry.gameId || '';
  const entries = allEntries.filter(entry =>
    (showInstalled || !entry.installed)
    && (kind === 'all' || entry.kind === kind)
    && (game === 'all' || entryGameKey(entry) === game)
    && [entry.name, entry.description, entry.author, entry.gameId ?? '', entry.gameName ?? '', ...entry.tags]
      .join(' ')
      .toLowerCase()
      .includes(query.toLowerCase()));

  // Models belong to no game.
  const modelGroup = (Object.keys(modelKinds) as ModelGroup[]).find(id => modelKinds[id] === kind) ?? null;
  const showModels = !!modelCommand && (modelGroup || kind === 'all' && game === 'all');
  const version = (entry: Entry) => 'v' + (entry.installed && entry.installedVersion || entry.version);
  const badge = (items: Entry[]) => items.some(entry => entry.updateAvailable) ? <Badge tone="warning">Update available</Badge>
    : items.every(entry => entry.installed) ? <Badge tone="success">Installed</Badge> : undefined;

  const gameGroups: { gameId: string; entries: Entry[] }[] = [];
  const groupIndex = new Map<string, number>();
  const generalEntries: Entry[] = [];
  const themeEntries: Entry[] = [];
  for (const entry of entries) {
    if (entry.gameId) {
      const idx = groupIndex.get(entry.gameId);
      if (idx === undefined) {
        groupIndex.set(entry.gameId, gameGroups.length);
        gameGroups.push({ gameId: entry.gameId, entries: [entry] });
      } else {
        gameGroups[idx].entries.push(entry);
      }
    } else if (entry.kind === 'theme') {
      themeEntries.push(entry);
    } else {
      generalEntries.push(entry);
    }
  }

  const availableGames = (() => {
    const seen = new Map<string, string>();
    for (const entry of allEntries) {
      if (!entry.gameId || (!showInstalled && entry.installed)) continue;
      const key = entryGameKey(entry);
      if (!seen.has(key)) {
        seen.set(key, entry.gameName || getGameMeta(entry.gameId, installedPlugins.find(plugin => plugin.id === entry.gameId)?.name).title);
      }
    }
    return [...seen.entries()].map(([id, label]) => ({ id, label }));
  })();

  const beginInstall = (entry: Entry) => {
    const missing = resolveMissingPrerequisites(entry, allEntries);
    if (missing.length) setPendingInstall({ entry, missing });
    else void run('install', selection(entry));
  };
  const updateButton = (entry: Entry, primary: boolean) => (
    <Button
      variant={primary ? 'primary' : 'secondary'}
      disabled={!!busy}
      busy={busy === entry.id}
      aria-label={`Update ${entry.name}`}
      onClick={() => beginInstall(entry)}
    >
      <Icon name="download" size={17} />Update
    </Button>
  );

  function resolvePluginId(groupEntries: Entry[], gameId: string): string | undefined {
    const installedEntryPlugin = groupEntries.find(e => e.installed && e.trainingPluginId)?.trainingPluginId;
    if (installedEntryPlugin) return installedEntryPlugin;
    if (groupEntries.some(e => e.installed && (e.kind === 'training-plugin' || e.kind === 'plugin'))
      && installedPlugins.some(p => p.id === gameId)) {
      return gameId;
    }
    return undefined;
  }

  return <div className="page-stack">
    <SectionHeader
      title="Marketplace"
      description="Game add-ons, scripts, controller packs, themes, voice models, text to speech, and language models."
      actions={<>
        <Button disabled={!!busy} onClick={() => void run('refresh')}><Icon name="refresh" size={17} />Refresh</Button>
        <Button onClick={() => openSource()}><Icon name="code" size={17} />Community repository</Button>
      </>}
    />

    {catalog?.retryPending && <Notice tone="warning">Studio will check again when it’s idle. You can also choose Refresh.</Notice>}
    {showInstalled && singleUpdate && <Card title={singleUpdate.name + ' update'} description={'Installed ' + singleUpdate.installedVersion + ' · Available ' + singleUpdate.version}>
      <div className="stack">
        <p>{singleUpdate.description}</p>
        <UpdateChangelog notes={updateNotesFor(singleUpdate)} />
        {singleUpdate.nativeCode && <p className="subtle">This add-on runs with your Windows permissions.</p>}
        <div className="row">
          <Button variant="primary" busy={busy === singleUpdate.id} disabled={!!busy}
            onClick={() => void run('install', selection(singleUpdate))}>
            <Icon name="download" size={16} />Update to {singleUpdate.version}
          </Button>
          <Button onClick={() => openSource(singleUpdate)}>View update source</Button>
        </div>
      </div>
    </Card>}
    {showInstalled && updates.length > 1 && <Card title="Available updates" description="Choose the add-ons to update. The others will stay on their current versions.">
      <div className="stack">
        <label className="check-row">
          <Checkbox checked={chosen.length === updates.length} disabled={!!busy}
            onChange={event => setSelected(event.target.checked ? updates.map(offerKey) : [])} />
          Select all updates
        </label>
        {updates.map(entry => {
          const key = offerKey(entry);
          return <div key={key} className="stack-sm">
            <label className="check-row">
              <Checkbox disabled={!!busy} checked={selected.includes(key)} onChange={event => {
                const checked = event.target.checked;
                setSelected(current => checked ? [...current, key] : current.filter(item => item !== key));
              }} />
              <span>{entry.name} <span className="subtle">{entry.installedVersion} → {entry.version}</span></span>
            </label>
            <UpdateChangelog notes={updateNotesFor(entry)} />
          </div>;
        })}
        {updates.some(entry => entry.nativeCode) && <p className="subtle">Native add-ons run with your Windows permissions. Review the source before updating.</p>}
        <div className="row"><Button variant="primary" disabled={!!busy || !chosen.length} busy={busy === 'updates'}
          onClick={() => void updateSelected()}><Icon name="download" size={16} />Update selected ({chosen.length})</Button></div>
      </div>
    </Card>}
    {progress && <Notice>{progress}</Notice>}

    {!modelGroup && <label className="check-row">
      <Checkbox checked={showInstalled} onChange={event => {
        const checked = event.target.checked;
        setShowInstalled(checked);
        if (!checked && !allEntries.some(entry => !entry.installed && entryGameKey(entry) === game)) setGame('all');
      }} />
      Show Installed Addons
    </label>}
    <div className={'marketplace-filters' + (modelGroup ? ' without-game' : '')}>
      <Field label="Search">
        <Input type="search" placeholder="Search Marketplace" value={query} onChange={event => setQuery(event.target.value)} />
      </Field>
      <Field label="Category">
        <Select value={kind} onValueChange={value => { setKind(value); if (Object.values(modelKinds).includes(value)) setGame('all'); }}>
          <SelectOption value="all">All categories</SelectOption>
          {Object.entries(filterKinds).map(([id, label]) => <SelectOption key={id} value={id}>{label}</SelectOption>)}
          {modelCommand && <SelectOption value={modelKinds.voice}>Voice models</SelectOption>}
          {modelCommand && <SelectOption value={modelKinds.speech}>Text to speech models</SelectOption>}
          {modelCommand && <SelectOption value={modelKinds.transcription}>Speech to text models</SelectOption>}
          {modelCommand && <SelectOption value={modelKinds.llm}>Language models</SelectOption>}
        </Select>
      </Field>
      {!modelGroup && <Field label="Game">
        <Select value={game} onValueChange={setGame}>
          <SelectOption value="all">All games</SelectOption>
          {availableGames.map(item => <SelectOption key={item.id} value={item.id}>{item.label}</SelectOption>)}
        </Select>
      </Field>}
    </div>

    {busy === 'refresh' && !catalog?.loaded && !allEntries.length ? (
      <Card><p>Loading add-ons…</p></Card>
    ) : entries.length ? (
      <>
        {gameGroups.length > 0 && (
          <section className="page-stack" aria-label="Games">
            <h2>Games</h2>
            <div className="marketplace-grid">
            {gameGroups.map(group => {
              const primaryEntry = group.entries.find(e => e.kind === 'training-plugin' || e.kind === 'plugin') || group.entries[0];
              const single = group.entries.length === 1;
              const meta = getGameMeta(group.gameId, installedPlugins.find(plugin => plugin.id === group.gameId)?.name
                || group.entries.find(entry => entry.id === group.gameId)?.name);
              const descriptor = gameDescriptors.find(d => d.id === group.gameId || d.packageId === primaryEntry?.id);
              const title = gameGroupTitle(group.entries, meta.title, descriptor?.gameName);
              const coverUrl = group.entries.find(e => e.coverUrl)?.coverUrl || descriptor?.coverUrl || null;
              const interactivePluginId = resolvePluginId(group.entries, group.gameId);
              const canOpen = Boolean(interactivePluginId && openGameAddon);

              const prerequisiteNote = (entry: Entry) => {
                if (!entry.prerequisites?.length) return '';
                const names = entry.prerequisites.map(reqId => allEntries.find(item => item.id === reqId)?.name ?? reqId);
                return 'Requires: ' + names.join(', ');
              };
              const item = (entry: Entry) => {
                const requires = prerequisiteNote(entry);
                return {
                  description: requires ? entry.description + ' ' + requires + '.' : entry.description,
                  meta: [!entry.localOnly && entry.author, version(entry)].filter(Boolean).join(' · '),
                  source: entry.localOnly ? undefined : { open: () => openSource(entry) },
                };
              };
              const install = (entry: Entry) => <Button variant="primary" disabled={!!busy} busy={busy === entry.id}
                onClick={() => beginInstall(entry)}><Icon name="download" size={17} />Install</Button>;
              const actions = <>
                {canOpen && <Button variant="primary" disabled={!!busy && busy !== 'refresh'} busy={busy === `open:${group.gameId}`}
                  aria-label={`Open ${title}`}
                  onClick={() => void launchGame(group.gameId, interactivePluginId!, meta.title)}>
                  <Icon name="play" size={17} />Open</Button>}
                {single && (!primaryEntry.installed ? install(primaryEntry) : primaryEntry.updateAvailable && updateButton(primaryEntry, !canOpen))}
              </>;
              return <MarketplaceCard key={group.gameId} title={title} badge={badge(group.entries)}
                cover={<GameCover title={title} imageUrl={coverUrl} />}
                actions={canOpen || (single && (!primaryEntry.installed || Boolean(primaryEntry.updateAvailable))) ? actions : undefined}>
                {group.entries.map(entry => <MarketplaceDetails key={entry.id + entry.version} {...item(entry)}
                  title={!single || !title.includes(entry.name) ? entry.name : undefined}
                  actions={!single && (!entry.installed ? install(entry) : entry.updateAvailable ? updateButton(entry, false) : undefined)} />)}
              </MarketplaceCard>;
            })}
            </div>
          </section>
        )}

        {generalEntries.length > 0 && (
          <section className="page-stack" aria-label="Scripts and general add-ons">
            <h2>Scripts &amp; general add-ons</h2>
            <div className="marketplace-grid">
              {generalEntries.map(entry => {
                const workspace = entry.installed ? workspaceDescriptors.find(w => w.packageId === entry.id || w.id === entry.id) : undefined;
                const coverUrl = entry.coverUrl || workspace?.coverUrl || null;
                const canOpen = Boolean(workspace && openWorkspace);
                const canUpdate = Boolean(entry.installed && entry.updateAvailable);
                const reqText = entry.prerequisites?.length
                  ? ' Requires: ' + entry.prerequisites.map(reqId => allEntries.find(item => item.id === reqId)?.name ?? reqId).join(', ') + '.'
                  : '';
                return <MarketplaceCard key={entry.id + entry.version} title={entry.name} badge={badge([entry])}
                  cover={coverUrl ? <img src={coverUrl} alt="" loading="lazy" /> : undefined}
                  icon={entry.kind === 'script' ? 'code' : entry.kind === 'training-plugin' ? 'book' : entry.kind === 'plugin' && entry.nativeCode ? 'plugins' : 'gamepad'}
                  description={entry.description + reqText} meta={[entry.author, version(entry)].filter(Boolean).join(' · ')}
                  source={{ open: () => openSource(entry) }}
                  actions={canOpen || canUpdate
                    ? <>
                      {canOpen && workspace && openWorkspace && (
                        <Button variant="primary" aria-label={`Open ${workspace.sidebarPage.label}`} onClick={() => openWorkspace(workspace.sidebarPage.id)}>
                          <Icon name={workspace.sidebarPage.icon || 'code'} size={17} />Open</Button>
                      )}
                      {canUpdate && updateButton(entry, !canOpen)}
                    </>
                    : !entry.installed && <Button variant="primary" disabled={!!busy} busy={busy === entry.id}
                      onClick={() => beginInstall(entry)}><Icon name="download" size={17} />Install</Button>} />;
              })}
            </div>
          </section>
        )}

        {themeEntries.length > 0 && (
          <section className="page-stack" aria-label="Themes">
            <h2>Themes</h2>
            <div className="marketplace-grid">
              {themeEntries.map(entry => {
                const theme = themes.find(item => item.id === entry.id);
                return <MarketplaceCard key={entry.id + entry.version} title={entry.name} badge={badge([entry])}
                  cover={entry.coverUrl ? <img src={entry.coverUrl} alt="" /> : theme && <ThemePicture colors={theme.colors} base={theme.base} />}
                  description={entry.description} meta={[entry.author, version(entry)].filter(Boolean).join(' · ')}
                  source={{ open: () => openSource(entry) }}
                  actions={entry.installed
                    ? <>{theme && <UseThemeButton theme={theme} />}{entry.updateAvailable && updateButton(entry, !theme)}</>
                    : <Button variant="primary" disabled={!!busy} busy={busy === entry.id}
                      onClick={() => void run('install', selection(entry))}><Icon name="download" size={17} />Install</Button>} />;
              })}
            </div>
          </section>
        )}
      </>
    ) : !modelGroup && !(showModels && modelMatches) && (
      <EmptyState
        headingLevel={2}
        icon="store"
        title={!showInstalled || query || kind !== 'all' || game !== 'all' ? 'No matching add-ons' : 'No add-ons available'}
        description={!showInstalled || query || kind !== 'all' || game !== 'all' ? 'Change the search or filters.' : 'Use the community repository to contribute a package.'}
      />
    )}

    {showModels && <ModelsPanel command={modelCommand} openVoice={openVoice} query={query} group={modelGroup}
      onMatches={setModelMatches} openAll={group => { setKind(modelKinds[group]); setQuery(''); }} />}

    <Modal open={pendingInstall !== null} onClose={() => setPendingInstall(null)}
      title={pendingInstall ? 'Install ' + pendingInstall.entry.name + ' and required add-ons?' : ''}
      description={pendingInstall ? 'Agreeing to install ' + pendingInstall.entry.name + ' will also install these required add-ons first:' : ''}
      footer={<>
        <Button onClick={() => setPendingInstall(null)}>Cancel</Button>
        <Button variant="primary" onClick={() => {
          if (!pendingInstall) return;
          const { entry, missing } = pendingInstall;
          setPendingInstall(null);
          void run('install', { ...selection(entry), prerequisites: missing.map(selection) });
        }}><Icon name="download" size={16} />Install all</Button>
      </>}>
      {pendingInstall && <div className="stack">
        <ul>
          {pendingInstall.missing.map(req => <li key={req.id}>{req.name} <span className="subtle">v{req.version}</span></li>)}
        </ul>
        {[...pendingInstall.missing, pendingInstall.entry].some(item => item.nativeCode) &&
          <p className="subtle">Native add-ons run with your Windows permissions. Review their source before installing.</p>}
      </div>}
    </Modal>
  </div>;
}

import { useEffect, useRef, useState, type ComponentProps, type ReactNode } from 'react';
import { getGameMeta } from '../games';
import { Button, Card, Checkbox, EmptyState, Field, Icon, Input, Notice, SectionHeader, Select, SelectOption, Tabs } from '../ui';
import { ModelsPanel } from './ModelsPanel';

type Entry = {
  id: string;
  name: string;
  description: string;
  author: string;
  version: string;
  kind: 'script' | 'plugin' | 'controller-profile' | 'training-plugin';
  gameId?: string;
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
};

const filterKinds: Record<Entry['kind'], string> = {
  script: 'Game scripts',
  'controller-profile': 'Controller packs',
  plugin: 'Game add-ons',
  'training-plugin': 'Vision add-ons',
};

const offerKey = (entry: Entry) => [entry.id, entry.version, entry.manifestSha256].join('@');
const selection = ({ id, version, manifestSha256 }: Entry) => ({ id, version, manifestSha256 });

/** Marketplace opens on games and add-ons. AI models have their own tab. */
export function MarketplaceWorkspace({ initialTab = 'addons', modelCommand, openVoice, ...page }:
  Omit<ComponentProps<typeof MarketplacePage>, 'tabs'> & {
    initialTab?: 'addons' | 'models'; modelCommand: (action: string, args?: any) => Promise<any>; openVoice?: () => void;
  }) {
  const [tab, setTab] = useState<string>(initialTab);
  const tabs = <Tabs ariaLabel="Marketplace sections" value={tab} onChange={setTab}
    items={[{ id: 'addons', label: 'Games & add-ons' }, { id: 'models', label: 'AI models' }]} />;
  return tab === 'models' ? <div className="page-stack">
    <SectionHeader title="Marketplace" description="AI models that run on this PC." />
    {tabs}
    <ModelsPanel command={modelCommand} openVoice={openVoice} />
  </div> : <MarketplacePage {...page} tabs={tabs} />;
}

export function MarketplacePage({
  state,
  installedPlugins = [],
  gameDescriptors = [],
  command,
  openGameAddon,
  openTraining,
  controllerPacks = [],
  openControllerPacks,
  tabs,
}: {
  state: any;
  installedPlugins?: { id: string; name?: string }[];
  gameDescriptors?: { id: string; packageId?: string; version?: string; coverUrl?: string | null }[];
  command: (action: string, args?: any) => Promise<any>;
  openGameAddon?: (addon: { gameId: string; pluginId: string; title: string; coverUrl?: string | null }) => Promise<any>;
  openTraining?: (pluginId: string) => Promise<any>;
  controllerPacks?: { moves?: unknown[]; manifest?: { id?: string } }[];
  openControllerPacks?: (packId?: string) => void;
  tabs?: ReactNode;
}) {
  const hasMoves = (entry: Entry) => entry.installed && !!openControllerPacks
    && controllerPacks.some(pack => pack.manifest?.id === entry.id && !!pack.moves?.length);
  const [catalog, setCatalog] = useState(state);
  const [query, setQuery] = useState('');
  const [kind, setKind] = useState('all');
  const [game, setGame] = useState('all');
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const requested = useRef(false);
  const [selected, setSelected] = useState<string[]>([]);
  const [progress, setProgress] = useState('');
  const updates = (catalog?.entries ?? []).filter((entry: Entry) => entry.installed && entry.updateAvailable) as Entry[];
  const singleUpdate = updates.length === 1 ? updates[0] : null;
  const chosen = updates.filter(entry => selected.includes(offerKey(entry)));

  // Capture the reviewed set. A refresh cannot silently substitute a different manifest.
  async function updateSelected() {
    if (busy || !chosen.length) return;
    setBusy('updates'); setError(''); setMessage('');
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
      if (updated.length) setMessage('Updated ' + updated.join(', ') + '.');
      if (failures.length) setError('Could not update ' + failures.join('. '));
    } finally {
      setBusy(''); setProgress('');
    }
  }

  useEffect(() => {
    if (state?.loaded || state?.retryPending) setCatalog(state);
  }, [state]);

  const openSource = (entry?: Entry) => {
    void command('sourceOpen', entry ? { id: entry.id, version: entry.version } : {}).catch(reason => setError(String(reason)));
  };

  async function run(action: string, args?: any) {
    setBusy(action === 'install' ? args.id : action);
    setError('');
    setMessage('');
    try {
      const result = await command(action, args);
      if (result?.entries) setCatalog(result);
      if (action === 'install') {
        const entry = result?.entries?.find((item: Entry) => item.id === args.id);
        setMessage(updates.some(item => item.id === args.id) ? 'Updated ' + (entry?.name ?? args.id) + '.' : entry?.kind === 'training-plugin'
          ? 'Plugin installed. Open it from Plugins or the game card below.'
          : 'Package installed. Open Controller → Plugins to use it.');
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  async function launchGame(gameId: string, pluginId: string, title: string, coverUrl?: string | null) {
    if (!openGameAddon) return;
    setBusy(`open:${gameId}`);
    setError('');
    setMessage('');
    try { await openGameAddon({ gameId, pluginId, title, coverUrl }); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setBusy(''); }
  }

  async function launchTraining(entry: Entry) {
    if (!entry.trainingPluginId || !openTraining) return;
    setBusy(entry.id + ':training');
    setError('');
    setMessage('');
    try { await openTraining(entry.trainingPluginId); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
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
      id: descriptor.packageId, gameId: plugin.id, trainingPluginId: plugin.id,
      name: plugin.name || getGameMeta(plugin.id).title, kind: 'training-plugin', version: descriptor.version,
      installed: true, installedVersion: descriptor.version, localOnly: true, coverUrl: descriptor.coverUrl,
      description: 'Installed on this PC', tags: [], author: '', license: '',
    });
  }

  const entries = allEntries.filter(entry =>
    (kind === 'all' || entry.kind === kind)
    && (game === 'all' || entry.gameId === game)
    && [entry.name, entry.description, entry.author, entry.gameId ?? '', ...entry.tags]
      .join(' ')
      .toLowerCase()
      .includes(query.toLowerCase()));

  const gameGroups: { gameId: string; entries: Entry[] }[] = [];
  const groupIndex = new Map<string, number>();
  const generalEntries: Entry[] = [];
  for (const entry of entries) {
    if (entry.gameId) {
      const idx = groupIndex.get(entry.gameId);
      if (idx === undefined) {
        groupIndex.set(entry.gameId, gameGroups.length);
        gameGroups.push({ gameId: entry.gameId, entries: [entry] });
      } else {
        gameGroups[idx].entries.push(entry);
      }
    } else {
      generalEntries.push(entry);
    }
  }

  const availableGames = [...new Set<string>(allEntries.flatMap(entry => entry.gameId ? [entry.gameId] : []))];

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
      description="Game-specific workspaces, vision plugins, and controller packs."
      actions={<>
        <Button disabled={!!busy} onClick={() => void run('refresh')}><Icon name="refresh" size={17} />Refresh</Button>
        <Button onClick={() => openSource()}><Icon name="code" size={17} />Community repository</Button>
      </>}
    />
    {tabs}

    {catalog?.retryPending && <Notice tone="warning">Studio will check again when it’s idle. You can also choose Refresh.</Notice>}
    {singleUpdate && <Card title={singleUpdate.name + ' update'} description={'Installed ' + singleUpdate.installedVersion + ' · Available ' + singleUpdate.version}>
      <div className="stack">
        <p>{singleUpdate.description}</p>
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
    {updates.length > 1 && <Card title="Available updates" description="Choose the add-ons to update. The others will stay on their current versions.">
      <div className="stack">
        <label className="check-row">
          <Checkbox checked={chosen.length === updates.length} disabled={!!busy}
            onChange={event => setSelected(event.target.checked ? updates.map(offerKey) : [])} />
          Select all updates
        </label>
        {updates.map(entry => {
          const key = offerKey(entry);
          return <label key={key} className="check-row">
            <Checkbox disabled={!!busy} checked={selected.includes(key)} onChange={event => {
              const checked = event.target.checked;
              setSelected(current => checked ? [...current, key] : current.filter(item => item !== key));
            }} />
            <span>{entry.name} <span className="subtle">{entry.installedVersion} → {entry.version}</span></span>
          </label>;
        })}
        {updates.some(entry => entry.nativeCode) && <p className="subtle">Native add-ons run with your Windows permissions. Review the source before updating.</p>}
        <div className="row"><Button variant="primary" disabled={!!busy || !chosen.length} busy={busy === 'updates'}
          onClick={() => void updateSelected()}><Icon name="download" size={16} />Update selected ({chosen.length})</Button></div>
      </div>
    </Card>}
    {progress && <Notice>{progress}</Notice>}

    <div className="marketplace-filters">
      <Field label="Search">
        <Input type="search" placeholder="Search Marketplace" value={query} onChange={event => setQuery(event.target.value)} />
      </Field>
      <Field label="Content type">
        <Select value={kind} onValueChange={setKind}>
          <SelectOption value="all">All types</SelectOption>
          {Object.entries(filterKinds).map(([id, label]) => <SelectOption key={id} value={id}>{label}</SelectOption>)}
        </Select>
      </Field>
      <Field label="Game">
        <Select value={game} onValueChange={setGame}>
          <SelectOption value="all">All games</SelectOption>
          {availableGames.map(id => <SelectOption key={id} value={id}>{getGameMeta(id, installedPlugins.find(plugin => plugin.id === id)?.name).title}</SelectOption>)}
        </Select>
      </Field>
    </div>

    {error && <Notice tone="danger">{error}</Notice>}
    {(message || catalog?.statusMessage) && <Notice tone="success">{message || catalog?.statusMessage}</Notice>}

    {busy === 'refresh' && !catalog?.loaded && !allEntries.length ? (
      <Card><p>Loading add-ons…</p></Card>
    ) : entries.length ? (
      <>
        {gameGroups.length > 0 && (
          <section className="addons-games-grid" aria-label="Games">
            {gameGroups.map(group => {
              const primaryEntry = group.entries.find(e => e.kind === 'training-plugin' || e.kind === 'plugin') || group.entries[0];
              const single = group.entries.length === 1;
              const meta = getGameMeta(group.gameId, installedPlugins.find(plugin => plugin.id === group.gameId)?.name
                || group.entries.find(entry => entry.id === group.gameId)?.name);
              const descriptor = gameDescriptors.find(d => d.id === group.gameId || d.packageId === primaryEntry?.id);
              const coverUrl = group.entries.find(e => e.coverUrl)?.coverUrl || descriptor?.coverUrl || null;
              const interactivePluginId = resolvePluginId(group.entries, group.gameId);
              const trainingEntry = group.entries.find(e => e.installed && e.trainingPluginId);
              const canOpen = Boolean(interactivePluginId && openGameAddon);

              return (
                <Card key={group.gameId} className="game-addon-card">
                  <div className="game-addon-card-cover">
                    {coverUrl
                      ? <img src={coverUrl} alt={`${meta.title} cover art`} />
                      : <div className="game-cover-fallback" style={{ ['--game-accent' as any]: meta.accent }} />}
                    <div className="game-addon-card-overlay">
                      <h2>{meta.title}</h2>
                    </div>
                  </div>
                  <div className="game-addon-packages">
                    {group.entries.map(entry => {
                      const metaLine = [
                        !entry.localOnly && entry.author,
                        entry.installed ? `Installed ${entry.installedVersion || entry.version}` : `v${entry.version}`,
                      ].filter(Boolean).join(' · ');
                      return (
                        <div key={entry.id + entry.version} className="game-addon-package">
                          {(!single || entry.name !== meta.title) && <h3>{entry.name}</h3>}
                          <p className="subtle game-addon-package-desc">{entry.description}</p>
                          <div className="game-addon-meta-row">
                            <span className="subtle game-addon-package-meta">{metaLine}</span>
                            {!entry.localOnly && (
                              <Button variant="ghost" className="game-addon-source-btn" onClick={() => openSource(entry)}>
                                Source<Icon name="arrowUpRight" size={15} />
                              </Button>
                            )}
                          </div>
                          {hasMoves(entry) && <Button onClick={() => openControllerPacks?.(entry.id)}><Icon name="gamepad" size={17} />Set up moves</Button>}
                          {!single && !entry.installed && (
                            <Button
                              variant="primary"
                              disabled={!!busy}
                              busy={busy === entry.id}
                              onClick={() => void run('install', selection(entry))}
                            >
                              <Icon name="download" size={16} />Install
                            </Button>
                          )}
                        </div>
                      );
                    })}
                  </div>
                  {(canOpen || (trainingEntry && openTraining) || (single && primaryEntry && !primaryEntry.installed)) && (
                    <div className="game-addon-card-footer">
                      {canOpen && (
                        <Button variant="primary" disabled={!!busy && busy !== 'refresh'} busy={busy === `open:${group.gameId}`}
                          onClick={() => void launchGame(group.gameId, interactivePluginId!, meta.title, coverUrl)}>
                          <Icon name="play" size={17} />Open {meta.title}
                        </Button>
                      )}
                      {trainingEntry && openTraining && (
                        <Button disabled={!!busy} busy={busy === trainingEntry.id + ':training'} onClick={() => void launchTraining(trainingEntry)}>
                          <Icon name="book" size={17} />Open training
                        </Button>
                      )}
                      {single && primaryEntry && !primaryEntry.installed && (
                        <Button
                          variant="primary"
                          disabled={!!busy}
                          busy={busy === primaryEntry.id}
                          onClick={() => void run('install', selection(primaryEntry))}
                        >
                          <Icon name="download" size={16} />Install
                        </Button>
                      )}
                    </div>
                  )}
                </Card>
              );
            })}
          </section>
        )}

        {generalEntries.length > 0 && (
          <section className="page-stack" aria-label="Scripts and general add-ons">
            <h2>Scripts &amp; general add-ons</h2>
            <div className="marketplace-grid">
              {generalEntries.map(entry => (
                <Card key={entry.id + entry.version} className="marketplace-item">
                  <div className="marketplace-item-head">
                    <Icon name={entry.kind === 'script' ? 'code' : entry.kind === 'training-plugin' ? 'book' : 'gamepad'} size={20} />
                    <h3 className="marketplace-item-title">{entry.name}</h3>
                  </div>
                  <p className="subtle marketplace-item-description">{entry.description}</p>
                  <div className="marketplace-item-meta">
                    <p className="subtle">{[
                      entry.author,
                      entry.installed ? `Installed ${entry.installedVersion || entry.version}` : `v${entry.version}`,
                    ].filter(Boolean).join(' · ')}</p>
                  </div>
                  <div className="marketplace-item-actions">
                    {entry.installed && entry.trainingPluginId && openTraining ? (
                      <Button variant="primary" disabled={!!busy} busy={busy === entry.id + ':training'} onClick={() => void launchTraining(entry)}>
                        <Icon name="book" size={17} />Open training
                      </Button>
                    ) : hasMoves(entry) ? (
                      <Button variant="primary" onClick={() => openControllerPacks?.(entry.id)}>
                        <Icon name="gamepad" size={17} />Set up moves
                      </Button>
                    ) : (
                      <Button
                        variant="primary"
                        disabled={!!busy || entry.installed}
                        busy={busy === entry.id}
                        onClick={() => void run('install', selection(entry))}
                      >
                        <Icon name={entry.installed ? 'check' : 'download'} size={17} />
                        {entry.installed ? 'Installed' : 'Install'}
                      </Button>
                    )}
                    <Button variant="ghost" onClick={() => openSource(entry)}>
                      Source<Icon name="arrowUpRight" size={15} />
                    </Button>
                  </div>
                </Card>
              ))}
            </div>
          </section>
        )}
      </>
    ) : (
      <EmptyState
        headingLevel={2}
        icon="store"
        title={query || kind !== 'all' || game !== 'all' ? 'No matching add-ons' : 'No add-ons available'}
        description={query || kind !== 'all' || game !== 'all' ? 'Change the search or filters.' : 'Use the community repository to contribute a package.'}
      />
    )}
  </div>;
}

import { useState } from 'react';
import { getGameMeta } from '../games';
import { Badge, Button, Card, EmptyState, Icon, Notice, SectionHeader } from '../ui';

type MarketplaceEntry = {
  id: string;
  name: string;
  description: string;
  author: string;
  version: string;
  kind: 'script' | 'plugin' | 'controller-profile' | 'training-plugin';
  gameId?: string;
  installed: boolean;
  installedVersion?: string | null;
  updateAvailable?: boolean;
  coverUrl?: string | null;
  trainingPluginId?: string;
  localOnly?: boolean;
};

export function PluginsPage({
  marketplace,
  installedPlugins = [],
  gameDescriptors = [],
  controllerPacks = [],
  runningPluginId = '',
  openGameAddon,
  openTraining,
  openControllerPacks,
  openMarketplace,
}: {
  marketplace?: { entries?: MarketplaceEntry[] };
  installedPlugins?: { id: string; name?: string }[];
  gameDescriptors?: { id: string; packageId?: string; version?: string; coverUrl?: string | null }[];
  controllerPacks?: { key: string; moves?: unknown[]; manifest?: { id?: string; name?: string; version?: string; description?: string; gameId?: string; controllerTrainer?: unknown } }[];
  runningPluginId?: string;
  openGameAddon?: (addon: { gameId: string; pluginId: string; title: string; coverUrl?: string | null }) => Promise<any>;
  openTraining?: (pluginId: string) => Promise<any>;
  openControllerPacks?: (packId?: string) => void;
  openMarketplace: () => void;
}) {
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');

  const installedEntries: MarketplaceEntry[] = (marketplace?.entries ?? []).filter((entry: MarketplaceEntry) => entry.installed);
  for (const descriptor of gameDescriptors) {
    const plugin = installedPlugins.find(item => item.id === descriptor.id);
    if (!plugin || !descriptor.packageId || !descriptor.version || installedEntries.some(entry => entry.id === descriptor.packageId)) continue;
    installedEntries.push({
      id: descriptor.packageId,
      gameId: plugin.id,
      trainingPluginId: plugin.id,
      name: plugin.name || getGameMeta(plugin.id).title,
      kind: 'training-plugin',
      version: descriptor.version,
      installed: true,
      installedVersion: descriptor.version,
      localOnly: true,
      coverUrl: descriptor.coverUrl,
      description: 'Installed on this PC',
      author: '',
    });
  }
  for (const plugin of installedPlugins) {
    if (installedEntries.some(entry => entry.gameId === plugin.id || entry.trainingPluginId === plugin.id || entry.id === plugin.id)) continue;
    const descriptor = gameDescriptors.find(d => d.id === plugin.id);
    installedEntries.push({
      id: descriptor?.packageId || plugin.id,
      gameId: plugin.id,
      trainingPluginId: plugin.id,
      name: plugin.name || getGameMeta(plugin.id).title,
      kind: 'training-plugin',
      version: descriptor?.version || 'Installed',
      installed: true,
      installedVersion: descriptor?.version,
      localOnly: true,
      coverUrl: descriptor?.coverUrl,
      description: 'Installed on this PC',
      author: '',
    });
  }
  for (const { manifest, moves } of controllerPacks) {
    if (!manifest?.gameId || !manifest.id || !moves?.length || installedEntries.some(entry => entry.id === manifest.id)) continue;
    installedEntries.push({
      id: manifest.id, gameId: manifest.gameId, name: manifest.name || manifest.id, kind: 'script', version: manifest.version || '',
      installed: true, installedVersion: manifest.version, localOnly: true, description: manifest.description || 'Installed on this PC', author: '',
    });
  }
  const hasMoves = (entry: MarketplaceEntry) => !!openControllerPacks && controllerPacks.some(pack => pack.manifest?.id === entry.id && !!pack.moves?.length);

  const gameGroups: { gameId: string; entries: MarketplaceEntry[] }[] = [];
  const groupIndex = new Map<string, number>();
  const generalEntries: MarketplaceEntry[] = [];
  for (const entry of installedEntries) {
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

  const standalonePacks = controllerPacks.filter(pack => {
    const manifestId = pack.manifest?.id;
    const gameId = pack.manifest?.gameId;
    return (!manifestId || !installedEntries.some(entry => entry.id === manifestId))
      && (!gameId || !gameGroups.some(group => group.gameId === gameId));
  });

  function resolvePluginId(groupEntries: MarketplaceEntry[], gameId: string): string | undefined {
    const entryPlugin = groupEntries.find(e => e.trainingPluginId)?.trainingPluginId;
    if (entryPlugin) return entryPlugin;
    if (installedPlugins.some(p => p.id === gameId)) return gameId;
    return undefined;
  }

  async function launchGame(gameId: string, pluginId: string, title: string, coverUrl?: string | null) {
    if (!openGameAddon) return;
    setBusy(`open:${gameId}`);
    setError('');
    try { await openGameAddon({ gameId, pluginId, title, coverUrl }); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setBusy(''); }
  }

  async function launchTraining(entry: MarketplaceEntry) {
    if (!entry.trainingPluginId || !openTraining) return;
    setBusy(`${entry.id}:training`);
    setError('');
    try { await openTraining(entry.trainingPluginId); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setBusy(''); }
  }

  const hasAny = gameGroups.length > 0 || generalEntries.length > 0 || standalonePacks.length > 0;

  return <div className="page-stack">
    <SectionHeader
      title="Plugins"
      description="Installed game plugins, scripts, and controller packs."
    />

    {error && <Notice tone="danger">{error}</Notice>}

    {hasAny ? (
      <>
        {gameGroups.length > 0 && (
          <section className="addons-games-grid" aria-label="Installed game plugins">
            {gameGroups.map(group => {
              const primaryEntry = group.entries.find(e => e.kind === 'training-plugin' || e.kind === 'plugin') || group.entries[0];
              const single = group.entries.length === 1;
              const meta = getGameMeta(group.gameId, installedPlugins.find(plugin => plugin.id === group.gameId)?.name
                || group.entries.find(entry => entry.id === group.gameId)?.name);
              const descriptor = gameDescriptors.find(d => d.id === group.gameId || d.packageId === primaryEntry?.id);
              const coverUrl = group.entries.find(e => e.coverUrl)?.coverUrl || descriptor?.coverUrl || null;
              const interactivePluginId = resolvePluginId(group.entries, group.gameId);
              const trainingEntry = group.entries.find(e => e.trainingPluginId);
              const hasUpdate = group.entries.some(e => e.updateAvailable);
              const isRunning = !!runningPluginId && runningPluginId === interactivePluginId;

              return (
                <Card key={group.gameId} className="game-addon-card">
                  <div className="game-addon-card-cover">
                    {coverUrl
                      ? <img src={coverUrl} alt={`${meta.title} cover art`} />
                      : <div className="game-cover-fallback" />}
                    <div className="game-addon-card-overlay">
                      <h2>{meta.title}</h2>
                    </div>
                  </div>
                  <div className="game-addon-packages">
                    {group.entries.map(entry => {
                      const versionText = entry.installedVersion || entry.version;
                      const metaLine = [!entry.localOnly && entry.author, versionText && `v${versionText}`].filter(Boolean).join(' · ');
                      return (
                        <div key={entry.id + entry.version} className="game-addon-package">
                          {(!single || entry.name !== meta.title) && <h3>{entry.name}</h3>}
                          <p className="subtle game-addon-package-desc">{entry.description}</p>
                          <div className="game-addon-meta-row">
                            <span className="subtle game-addon-package-meta">{metaLine}</span>
                            {isRunning && <Badge tone="mint">Running</Badge>}
                            {hasUpdate && !isRunning && <Badge tone="warning">Update available</Badge>}
                          </div>
                          {hasMoves(entry) && <Button onClick={() => openControllerPacks?.(entry.id)}><Icon name="gamepad" size={17} />Set up moves</Button>}
                        </div>
                      );
                    })}
                  </div>
                  {(interactivePluginId && openGameAddon) || (trainingEntry && openTraining) ? (
                    <div className="game-addon-card-footer">
                      {interactivePluginId && openGameAddon && (
                        <Button variant="primary" disabled={!!busy} busy={busy === `open:${group.gameId}`}
                          onClick={() => void launchGame(group.gameId, interactivePluginId, meta.title, coverUrl)}>
                          <Icon name="play" size={17} />Open {meta.title}
                        </Button>
                      )}
                      {trainingEntry && openTraining && (
                        <Button disabled={!!busy} busy={busy === `${trainingEntry.id}:training`} onClick={() => void launchTraining(trainingEntry)}>
                          <Icon name="book" size={17} />Open training
                        </Button>
                      )}
                    </div>
                  ) : null}
                </Card>
              );
            })}
          </section>
        )}

        {(generalEntries.length > 0 || standalonePacks.length > 0) && (
          <section className="page-stack" aria-label="Installed scripts and packs">
            {gameGroups.length > 0 && <h2>Scripts &amp; controller packs</h2>}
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
                      `v${entry.installedVersion || entry.version}`,
                      entry.updateAvailable ? 'Update available' : null,
                    ].filter(Boolean).join(' · ')}</p>
                  </div>
                  <div className="marketplace-item-actions">
                    {entry.trainingPluginId && openTraining ? (
                      <Button variant="primary" disabled={!!busy} busy={busy === `${entry.id}:training`} onClick={() => void launchTraining(entry)}>
                        <Icon name="book" size={17} />Open training
                      </Button>
                    ) : hasMoves(entry) ? (
                      <Button variant="primary" onClick={() => openControllerPacks?.(entry.id)}>
                        <Icon name="gamepad" size={17} />Set up moves
                      </Button>
                    ) : entry.kind === 'controller-profile' && openControllerPacks ? (
                      <Button variant="primary" onClick={() => openControllerPacks(entry.id)}>
                        <Icon name="gamepad" size={17} />Open in Controller
                      </Button>
                    ) : entry.updateAvailable ? (
                      <Button variant="primary" onClick={openMarketplace}>
                        <Icon name="download" size={17} />Update in Marketplace
                      </Button>
                    ) : (
                      <Badge tone="mint">Installed</Badge>
                    )}
                  </div>
                </Card>
              ))}
              {standalonePacks.map(pack => (
                <Card key={pack.key} className="marketplace-item">
                  <div className="marketplace-item-head">
                    <Icon name="gamepad" size={20} />
                    <h3 className="marketplace-item-title">{pack.manifest?.name || pack.manifest?.id || 'Controller pack'}</h3>
                  </div>
                  <p className="subtle marketplace-item-description">{pack.manifest?.description || 'Installed controller pack'}</p>
                  <div className="marketplace-item-meta">
                    <p className="subtle">{pack.manifest?.version ? `v${pack.manifest.version}` : 'Installed'}</p>
                  </div>
                  {openControllerPacks && (
                    <div className="marketplace-item-actions">
                      <Button variant="primary" onClick={() => openControllerPacks(pack.manifest?.id)}>
                        <Icon name="gamepad" size={17} />Open in Controller
                      </Button>
                    </div>
                  )}
                </Card>
              ))}
            </div>
          </section>
        )}
      </>
    ) : (
      <EmptyState
        headingLevel={2}
        icon="plugins"
        title="No plugins installed"
        description="Install game plugins, vision add-ons, or controller packs from Marketplace."
        action={
          <Button variant="primary" onClick={openMarketplace}>
            <Icon name="store" size={17} />Browse Marketplace
          </Button>
        }
      />
    )}
  </div>;
}

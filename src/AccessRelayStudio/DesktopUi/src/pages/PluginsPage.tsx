import { useState } from 'react';
import { ThemePicture, UseThemeButton } from '../components/ThemePicture';
import { gameCardTitle, gameGroupTitle, getGameMeta, type GameCardDescriptor } from '../games';
import { GameCover } from '../components/GameCover';
import type { InstalledTheme } from '../theme';
import { Badge, Button, ConfirmDialog, DeleteIcon, EmptyState, Icon, Modal, MarketplaceCard, MarketplaceDetails, Notice, SectionHeader } from '../ui';

type MarketplaceEntry = {
  id: string;
  name: string;
  description: string;
  author: string;
  version: string;
  kind: 'script' | 'plugin' | 'controller-profile' | 'training-plugin' | 'theme';
  gameId?: string;
  gameName?: string;
  installed: boolean;
  installedVersion?: string | null;
  updateAvailable?: boolean;
  coverUrl?: string | null;
  trainingPluginId?: string;
  localOnly?: boolean;
};

type Removal = { id: string; name: string; version?: string };

export function PluginsPage({
  uninstall,
  marketplace,
  themes = [],
  installedPlugins = [],
  gameDescriptors = [],
  workspaceDescriptors = [],
  controllerPacks = [],
  runningPluginId = '',
  openGameAddon,
  openWorkspace,
  openControllerPacks,
  openMarketplace,
}: {
  uninstall?: (id: string, version?: string) => Promise<unknown>;
  themes?: InstalledTheme[];
  marketplace?: { entries?: MarketplaceEntry[] };
  installedPlugins?: { id: string; name?: string }[];
  gameDescriptors?: GameCardDescriptor[];
  workspaceDescriptors?: { id: string; packageId: string; name: string; version: string; coverUrl?: string | null; sidebarPage: { id: string; label: string; icon: string } }[];
  controllerPacks?: { key: string; manifest?: { id?: string; name?: string; version?: string; description?: string; gameId?: string; gameName?: string; controllerTrainer?: unknown } }[];
  runningPluginId?: string;
  openGameAddon?: (addon: { gameId: string; pluginId: string; title: string }) => Promise<any>;
  openWorkspace?: (sidebarPageId: string) => void;
  openControllerPacks?: () => void;
  openMarketplace: () => void;
}) {
  const [choices, setChoices] = useState<Removal[]>([]);
  const [removing, setRemoving] = useState<Removal | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');

  const catalogEntries = (marketplace?.entries ?? []).filter((entry: MarketplaceEntry) => entry.installed);
  const installedEntries: MarketplaceEntry[] = catalogEntries.filter(entry => entry.kind !== 'theme');
  for (const descriptor of gameDescriptors) {
    const plugin = installedPlugins.find(item => item.id === descriptor.id);
    if (!plugin || !descriptor.packageId || !descriptor.version || installedEntries.some(entry => entry.id === descriptor.packageId)) continue;
    installedEntries.push({
      id: descriptor.packageId,
      gameId: plugin.id,
      gameName: descriptor.gameName,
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
      gameName: descriptor?.gameName,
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

  for (const ws of workspaceDescriptors) {
    if (installedEntries.some(entry => entry.id === ws.packageId)) continue;
    installedEntries.push({
      id: ws.packageId,
      name: ws.name,
      kind: 'plugin',
      version: ws.version,
      installed: true,
      installedVersion: ws.version,
      localOnly: true,
      coverUrl: ws.coverUrl,
      description: 'Installed workspace add-on',
      author: '',
    });
  }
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

  async function launchGame(gameId: string, pluginId: string, title: string) {
    if (!openGameAddon) return;
    setBusy(`open:${gameId}`);
    setError('');
    try { await openGameAddon({ gameId, pluginId, title }); }
    catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setBusy(''); }
  }

  function uninstallIcon(title: string, items: Removal[]) {
    if (!uninstall || !items.length) return null;
    return <DeleteIcon tooltip="Uninstall" label={`Uninstall ${title}`} disabled={!!busy}
      onActivate={() => items.length === 1 ? setRemoving(items[0]) : setChoices(items)} />;
  }
  const removal = (entry: MarketplaceEntry): Removal => ({
    id: entry.id, name: entry.name, version: entry.installedVersion || (entry.localOnly ? undefined : entry.version),
  });

  const hasAny = gameGroups.length > 0 || generalEntries.length > 0 || standalonePacks.length > 0 || themes.length > 0;

  return <div className="page-stack">
    <Modal open={choices.length > 0} title="Choose an add-on to uninstall" onClose={() => setChoices([])}>
      <div className="stack">{choices.map(item => <Button key={item.id} onClick={() => {
        setChoices([]);
        setRemoving(item);
      }}>{item.name}</Button>)}</div>
    </Modal>
    <ConfirmDialog open={!!removing} title={`Uninstall ${removing?.name}?`} confirmLabel="Uninstall"
      description="This removes all installed versions of this add-on. Saved profiles and macros stay on this PC, but features that use the add-on may stop working."
      onClose={() => setRemoving(null)}
      onConfirm={async () => { if (removing && uninstall) await uninstall(removing.id, removing.version); }} />
    <SectionHeader
      title="Add-ons"
      description="Installed game add-ons, scripts, controller packs, and themes."
    />

    {error && <Notice tone="danger">{error}</Notice>}

    {hasAny ? (
      <>
        {gameGroups.length > 0 && (
          <section className="page-stack" aria-label="Installed game add-ons">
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
              const hasUpdate = group.entries.some(e => e.updateAvailable);
              const isRunning = !!runningPluginId && runningPluginId === interactivePluginId;

              const canOpen = !!interactivePluginId && !!openGameAddon;
              const actions = <>
                {canOpen && <Button variant="primary" disabled={!!busy} busy={busy === `open:${group.gameId}`}
                  aria-label={`Open ${title}`}
                  onClick={() => void launchGame(group.gameId, interactivePluginId!, meta.title)}>
                  <Icon name="play" size={17} />Open</Button>}
              </>;
              return <MarketplaceCard key={group.gameId} title={title}
                corner={uninstallIcon(title, group.entries.map(removal))}
                badge={isRunning ? <Badge tone="mint">Running</Badge> : hasUpdate ? <Badge tone="warning">Update available</Badge> : undefined}
                cover={<GameCover title={title} imageUrl={coverUrl} />}
                actions={canOpen ? actions : undefined}>
                {group.entries.map(entry => {
                  const versionText = entry.installedVersion || entry.version;
                  return <MarketplaceDetails key={entry.id + entry.version} description={entry.description}
                    title={!single || !title.includes(entry.name) ? entry.name : undefined}
                    meta={[!entry.localOnly && entry.author, versionText && `v${versionText}`].filter(Boolean).join(' · ')} />;
                })}
              </MarketplaceCard>;
            })}
            </div>
          </section>
        )}

        {(generalEntries.length > 0 || standalonePacks.length > 0) && (
          <section className="page-stack" aria-label="Installed scripts and packs">
            {gameGroups.length > 0 && <h2>Scripts &amp; controller packs</h2>}
            <div className="marketplace-grid">
              {generalEntries.map(entry => {
                const ws = workspaceDescriptors.find(w => w.packageId === entry.id || w.id === entry.id);
                const coverUrl = entry.coverUrl || ws?.coverUrl || null;
                return <MarketplaceCard key={entry.id + entry.version} title={entry.name} description={entry.description}
                  cover={coverUrl ? <img src={coverUrl} alt="" loading="lazy" /> : undefined}
                  corner={uninstallIcon(entry.name, [removal(entry)])}
                  icon={ws ? (ws.sidebarPage.icon || 'code') : entry.kind === 'script' ? 'code' : entry.kind === 'training-plugin' ? 'book' : 'gamepad'}
                  badge={entry.updateAvailable ? <Badge tone="warning">Update available</Badge> : undefined}
                  meta={[entry.author, `v${entry.installedVersion || entry.version}`].filter(Boolean).join(' · ')}
                  actions={ws && openWorkspace
                    ? <Button variant="primary" aria-label={`Open ${ws.sidebarPage.label}`} onClick={() => openWorkspace(ws.sidebarPage.id)}>
                      <Icon name={ws.sidebarPage.icon || 'code'} size={17} />Open</Button>
                    : entry.kind === 'controller-profile' && openControllerPacks
                      ? <Button variant="primary" onClick={openControllerPacks}><Icon name="gamepad" size={17} />Open in Controls</Button>
                      : entry.updateAvailable && <Button variant="primary" onClick={openMarketplace}><Icon name="download" size={17} />Update in Marketplace</Button>} />;
              })}
              {standalonePacks.map(pack => (
                <MarketplaceCard key={pack.key} title={gameCardTitle(pack.manifest?.name || pack.manifest?.id || 'Controller pack', pack.manifest?.gameName)} icon="gamepad"
                  corner={pack.manifest?.id && uninstallIcon(pack.manifest.name || pack.manifest.id, [
                    { id: pack.manifest.id, name: pack.manifest.name || pack.manifest.id, version: pack.manifest.version },
                  ])}
                  description={pack.manifest?.description || 'Installed controller pack'}
                  meta={pack.manifest?.version ? `v${pack.manifest.version}` : 'Installed'}
                  actions={openControllerPacks && <Button variant="primary" onClick={openControllerPacks}>
                    <Icon name="gamepad" size={17} />Open in Controls</Button>} />
              ))}
            </div>
          </section>
        )}

        {themes.length > 0 && (
          <section className="page-stack" aria-label="Installed themes">
            <h2>Themes</h2>
            <div className="marketplace-grid">
              {themes.map(theme => {
                const entry = catalogEntries.find(item => item.id === theme.id);
                return <MarketplaceCard key={theme.id} title={theme.name} description={entry?.description || 'Installed on this PC'}
                  corner={uninstallIcon(theme.name, [theme])}
                  cover={<ThemePicture colors={theme.colors} base={theme.base} />}
                  badge={entry?.updateAvailable ? <Badge tone="warning">Update available</Badge> : undefined}
                  meta={[entry?.author, `v${theme.version}`].filter(Boolean).join(' · ')}
                  actions={<>
                    <UseThemeButton theme={theme} />
                    {entry?.updateAvailable && <Button onClick={openMarketplace}><Icon name="download" size={17} />Update in Marketplace</Button>}
                  </>} />;
              })}
            </div>
          </section>
        )}
      </>
    ) : (
      <EmptyState
        headingLevel={2}
        icon="plugins"
        title="No add-ons installed"
        description="Install game add-ons, scripts, or controller packs from Marketplace."
        action={
          <Button variant="primary" onClick={openMarketplace}>
            <Icon name="store" size={17} />Browse Marketplace
          </Button>
        }
      />
    )}
  </div>;
}

import * as React from 'react';
import * as ui from '../ui';
import { GameplayPreview } from '../components/GameplayPreview';
import { desktop } from '../api';
import type { CommandFn, GameUiDescriptor, GameUiHost, GameUiModule, PluginUiNotifications } from './api';

type Entry = { module?: GameUiModule; error?: string; retry?: () => void };
const Context = React.createContext<Record<string, Entry>>({});
const cache = new Map<string, Promise<GameUiModule>>();

// Studio and add-on integration tests bind the same controls and React instance.
// Loading the registry alone must not open the controller trainer bundle.
export async function loadGameUiHost(pluginId?: string): Promise<GameUiHost> {
  const { ControllerTrainer } = await import('../ControllerTrainer');
  const host: GameUiHost = { apiVersion: 1, React, ui, GameplayPreview, ControllerTrainer };
  if (pluginId) {
    const { AddonPoseModel } = await import('../pages/settings/PoseSettings');
    const command = async (action: string, args?: object) => {
      try { return await desktop.command('app.' + action, args); }
      catch (error) {
        if (action === 'poseSelectionSet') pluginNotifications(pluginId).post({
          tone: 'danger', title: 'Could not save pose model',
          message: error instanceof Error ? error.message : String(error),
        });
        throw error;
      }
    };
    host.PoseModelPicker = ({ label }) => <AddonPoseModel label={label} pluginId={pluginId} command={command} />;
  }
  return host;
}

// A failed notification must never break the add-on that sent it.
export function pluginNotifications(source: string): PluginUiNotifications {
  const send = (action: string, args: object) => { void desktop.command('app.notifications.' + action, { ...args, source }).catch(() => {}); };
  return { post: notification => send('post', { tone: 'info', ...notification }), withdraw: key => send('withdraw', { key }) };
}

function load(descriptor: GameUiDescriptor) {
  let pending = cache.get(descriptor.uiModule);
  if (!pending) {
    pending = (async () => {
      const url = new URL(descriptor.uiModule);
      if (url.origin !== 'https://plugins.accessrelay.test' || !url.pathname.startsWith('/plugins/') || url.search || url.hash)
        throw new Error('The add-on interface must be a checked, installed Studio resource.');
      const [entry, gameUiHost] = await Promise.all([
        import(/* @vite-ignore */ url.href), loadGameUiHost(descriptor.id),
      ]);
      if (typeof entry.createPlugin !== 'function') throw new Error('The add-on has no compatible interface entry point.');
      const module = entry.createPlugin({ ...gameUiHost, notifications: pluginNotifications(descriptor.id) }) as GameUiModule;
      if (!module || (typeof module.VisionWorkspace !== 'function' && typeof module.SidebarPage !== 'function')) throw new Error('The add-on has no compatible interface.');
      return module;
    })();
    cache.set(descriptor.uiModule, pending);
    void pending.catch(() => { if (cache.get(descriptor.uiModule) === pending) cache.delete(descriptor.uiModule); });
  }
  return pending;
}
export function GamePluginProvider({ descriptors = [], requested, initial = {}, children }: {
  descriptors?: GameUiDescriptor[]; requested?: string; initial?: Record<string, GameUiModule>; children: React.ReactNode
}) {
  const descriptor = descriptors.find(item => item.id === requested);
  const key = descriptor && JSON.stringify([descriptor.id, descriptor.version, descriptor.uiModule]);
  const [result, setResult] = React.useState<{ key: string; entry: Entry }>();
  const [attempt, retry] = React.useReducer(n => n + 1, 0);
  React.useEffect(() => {
    if (!descriptor || !key) return;
    let active = true;
    void load(descriptor).then(module => {
      if (active) setResult({ key, entry: { module } });
    }).catch(reason => {
      if (active) setResult({ key, entry: {
        error: reason instanceof Error ? reason.message : String(reason),
        retry: () => { setResult(undefined); retry(); },
      } });
    });
    return () => { active = false; };
  }, [key, attempt]);
  const entries: Record<string, Entry> = Object.fromEntries(Object.entries(initial).map(([id, module]) => [id, { module }]));
  if (descriptor && result && result.key === key) entries[descriptor.id] = result.entry;
  return <Context.Provider value={entries}>{children}</Context.Provider>;
}
export function useGamePluginRetry(id: string) { return React.useContext(Context)[id]?.retry; }
export function useGameVisionWorkspace(id: string) { return React.useContext(Context)[id]?.module?.VisionWorkspace; }
export function useGameControllerTuning(id?: string) { return React.useContext(Context)[id ?? '']?.module?.ControllerTuning; }
export function useWorkspaceSidebarPage(id: string) { return React.useContext(Context)[id]?.module?.SidebarPage; }
/** The command for an add-on's own page. Its history requests always read the add-on on screen, which may not be the
 *  selected one, whatever ID the page sent. Every page that shows an add-on must pass this one. */
export function useAddonCommand(id: string, command: CommandFn): CommandFn {
  return React.useCallback<CommandFn>((action, args) =>
    command(action, action.startsWith('history') ? { ...args, pluginId: id } : args), [id, command]);
}
export function useGamePluginError(id: string) { return React.useContext(Context)[id]?.error; }

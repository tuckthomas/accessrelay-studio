import { useCallback, useEffect } from 'react';
import { desktop } from '../api';
import type { SidebarPageProps, WorkspacePluginDescriptor, WorkspacePluginEvent } from '../game-plugins/api';
import { useGamePluginError, useGamePluginRetry, useWorkspaceSidebarPage } from '../game-plugins/registry';
import { Button, Notice, SectionHeader } from '../ui';

export function WorkspacePluginPage({
  descriptor,
  llmCommand,
  modelCommand,
  openMarketplaceCategory,
  openSettings,
}: {
  descriptor: WorkspacePluginDescriptor;
  llmCommand: SidebarPageProps['llmCommand'];
  modelCommand: SidebarPageProps['modelCommand'];
  openMarketplaceCategory: SidebarPageProps['openMarketplaceCategory'];
  openSettings: SidebarPageProps['openSettings'];
}) {
  const SidebarPage = useWorkspaceSidebarPage(descriptor.id);
  const error = useGamePluginError(descriptor.id);
  const retry = useGamePluginRetry(descriptor.id);
  const command = useCallback(
    (action: string, args?: Record<string, unknown>) => desktop.command(`workspace.${descriptor.id}.${action}`, args),
    [descriptor.id],
  );
  const subscribe = useCallback((listener: (event: WorkspacePluginEvent) => void) => {
    return desktop.subscribe(message => {
      if (message.type === 'workspaceEvent' && message.pluginId === descriptor.id) {
        listener({ type: message.eventType, payload: message.payload });
      }
    });
  }, [descriptor.id]);

  useEffect(() => {
    return () => { /* provider manages module lifecycle */ };
  }, []);

  if (error) {
    return <div className="page-stack">
      <SectionHeader title={descriptor.sidebarPage.label} description={descriptor.name} />
      <Notice tone="danger">
        <p>{error}</p>
        {retry && <div className="row"><Button variant="primary" onClick={retry}>Try again</Button></div>}
      </Notice>
    </div>;
  }
  if (!SidebarPage) {
    return <div className="page-stack">
      <SectionHeader title={descriptor.sidebarPage.label} description={descriptor.name} />
      <p role="status">Opening {descriptor.sidebarPage.label}…</p>
    </div>;
  }
  return <SidebarPage
    pluginId={descriptor.id}
    packageId={descriptor.packageId}
    name={descriptor.name}
    version={descriptor.version}
    command={command}
    subscribe={subscribe}
    llmCommand={llmCommand}
    modelCommand={modelCommand}
    openMarketplaceCategory={openMarketplaceCategory}
    openSettings={openSettings}
  />;
}

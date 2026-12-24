import type * as React from 'react';
import type * as Ui from '../ui';
import type { ControllerTrainer } from '../ControllerTrainer';
import type { NotificationTone } from '../api';
import type { GameplayPreview, GameplayWindowControls } from '../components/GameplayPreview';

export type { PageProps } from '../ui';
export type VisionMode = 'live' | 'training';
export type CommandFn = (action: string, args?: Record<string, unknown>) => Promise<any>;
export type GameControllerHost = {
  state: Record<string, any>;
  status: Record<string, any>;
  command: CommandFn;
};
export type VisionWorkspaceProps = Ui.PageProps & { mode: VisionMode; captureWindow?: GameplayWindowControls; controller?: GameControllerHost };
export type ControllerTuningProps = { command: Ui.PageProps['command']; variant?: string; id?: string; disabled?: boolean; onApplied?: () => Promise<void> };
export type PluginUiNotification = { message: string; title?: string; tone?: NotificationTone; key?: string; quiet?: boolean; liveOnly?: boolean; offersPage?: boolean };
/** The same service as `GamePluginContext.Notifications`. Studio names the add-on. */
export type PluginUiNotifications = { post: (notification: PluginUiNotification) => void; withdraw: (key: string) => void };
export type GameUiHost = { apiVersion: 1; React: typeof React; ui: typeof Ui; GameplayPreview: typeof GameplayPreview; ControllerTrainer?: typeof ControllerTrainer; notifications?: PluginUiNotifications };
export type GameUiModule = { VisionWorkspace?: React.ComponentType<VisionWorkspaceProps>; ControllerTuning?: React.ComponentType<ControllerTuningProps> };
export type GameUiDescriptor = { id: string; packageId: string; version: string; uiModule: string; coverUrl?: string | null; replayPracticeAvailable?: boolean | null };

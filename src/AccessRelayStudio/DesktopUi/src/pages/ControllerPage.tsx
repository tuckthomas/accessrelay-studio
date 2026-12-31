import { useState } from 'react';
import { GamePacks } from '../GamePacks';
import {
  ActionMenu, ActionMenuItem, Button, ConfirmDialog, DiscardDialog, Field, Icon, Input, Modal,
  Notice, ProfilePicker, SectionHeader, Select, SelectOption, StatusText, Tabs, Toggle,
  hasUnsavedChanges, useUnsavedChanges, type PageProps,
} from '../ui';
import { MappingEditor } from './controller/MappingEditor';
import { LuaEditor } from './controller/LuaEditor';
import { InputResponse } from './controller/InputResponse';
import { AccessibilityTab } from './controller/AccessibilityTab';

export function ControllerPage({ state, status, command }: PageProps) {
  const [tab, setTab] = useState('mapping');
  const [editScriptId, setEditScriptId] = useState<string | undefined>();
  const [profileAction, setProfileAction] = useState('');
  const [profileName, setProfileName] = useState('');
  const [profileBusy, setProfileBusy] = useState(false);
  const [deleteProfile, setDeleteProfile] = useState(false);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState('');
  const [originalProfileName, setOriginalProfileName] = useState('');
  useUnsavedChanges(!!profileAction && profileName !== originalProfileName);

  const [nextAction, setNextAction] = useState<(() => void) | null>(null);
  const transition = (action: () => void) => { if (hasUnsavedChanges()) setNextAction(() => action); else action(); };
  const profile = state.activeProfile || {};
  const live = status || state.status || {};
  const devices = live.devices || state.devices || [];
  const connectingOutput = !live.outputActive && (!!live.isStarting || busy === 'scriptsSet');
  const profileLocked = !!busy || !!live.training || !!live.recording?.isRecording;

  const stopReason = live.outputStatus && !/\boff\.?$/i.test(live.outputStatus) ? live.outputStatus : '';
  const deviceStatus: { text: string; tone: 'muted' | 'success' | 'warning' } =
    !live.switchesConnected && !(live.selectedDeviceId || state.selectedDeviceId) ? { text: 'Choose the controller you play with.', tone: 'muted' }
      : !live.connected ? { text: 'Controller disconnected', tone: 'warning' }
        : live.outputActive ? { text: live.outputStatus || 'Running', tone: 'success' }
          : connectingOutput ? { text: 'Starting…', tone: 'muted' }
            : stopReason ? { text: stopReason, tone: 'warning' }
              : { text: 'Connected, not started', tone: 'muted' };

  const act = async (action: string, args?: any) => {
    setBusy(action); setError('');
    try { return await command(action, args); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); throw e; }
    finally { setBusy(''); }
  };
  const perform = (action: string, args?: any) => { void act(action, args).catch(() => {}); };
  const nameAction = (action: string) => {
    const value = action === 'profileCreate' ? '' : profile.name + (action === 'profileDuplicate' ? ' copy' : '');
    setProfileName(value); setOriginalProfileName(value); setProfileAction(action);
  };
  const saveName = async () => {
    if (!profileName.trim()) return;
    setProfileBusy(true);
    try { await act(profileAction, { name: profileName.trim() }); setProfileAction(''); }
    catch {}
    finally { setProfileBusy(false); }
  };

  return <div className="page-stack">
    <SectionHeader
      title="Controls"
      description="Map a controller for PC games or Xbox Remote Play."
      actions={
        <ProfilePicker
          label="Controller profile"
          value={profile.id || ''}
          options={state.profiles || []}
          disabled={profileLocked}
          onSelect={id => transition(() => perform('profileSelect', { id }))}
          onCreate={() => transition(() => nameAction('profileCreate'))}
          actions={
            <ActionMenu label="Controller profile actions">
              <ActionMenuItem disabled={profileLocked} onSelect={() => nameAction('profileRename')}><Icon name="pencil" size={16} />Rename profile</ActionMenuItem>
              <ActionMenuItem disabled={profileLocked} onSelect={() => transition(() => nameAction('profileDuplicate'))}><Icon name="copy" size={16} />Duplicate profile</ActionMenuItem>
              <ActionMenuItem disabled={profileLocked} onSelect={() => transition(() => perform('profileImport'))}><Icon name="upload" size={16} />Import profile</ActionMenuItem>
              <ActionMenuItem disabled={profileLocked} onSelect={() => perform('profileExport')}><Icon name="download" size={16} />Export profile</ActionMenuItem>
              <ActionMenuItem disabled={profileLocked || (state.profiles || []).length < 2} onSelect={() => setDeleteProfile(true)}><Icon name="trash" size={16} />Delete profile</ActionMenuItem>
            </ActionMenu>
          }
        />
      }
    />
    {error && <Notice tone="danger">{error}</Notice>}
    {!error && live.autoConnectError && <Notice tone="warning">{live.autoConnectError}</Notice>}
    {!error && live.hideControllerError && <Notice tone="warning">{live.hideControllerError}</Notice>}

    <div className="controller-topline">
      <div className="controller-device">
        <span className="device-icon"><Icon name="gamepad" size={24} /></span>
        <div className="controller-device-copy">
          <div className="controller-device-row">
            <Select value={live.selectedDeviceId ?? state.selectedDeviceId ?? ''} disabled={!!live.coPilot?.enabled} aria-label="Input controller" onValueChange={selectionValue => perform('deviceSelect', { id: selectionValue })}>
              <SelectOption value="">{live.switchesConnected ? 'Adaptive switches' : 'Choose a controller'}</SelectOption>
              {live.coPilot?.enabled && !devices.some((device: any) => device.id === live.selectedDeviceId) && (
                <SelectOption value={live.selectedDeviceId}>Primary controller unavailable</SelectOption>
              )}
              {devices.map((device: any) => <SelectOption key={device.id} value={device.id}>{device.name}</SelectOption>)}
            </Select>
            <Button variant="ghost" className="icon-button" busy={busy === 'deviceRefresh'} title="Refresh controllers" aria-label="Refresh controllers" onClick={() => perform('deviceRefresh')}>
              <Icon name="refresh" size={18} />
            </Button>
          </div>
          <StatusText tone={deviceStatus.tone} live>{deviceStatus.text}</StatusText>
        </div>
      </div>
      <div className="controller-power">
        {live.outputActive && (
          <Toggle
            label="Run scripts"
            checked={!!live.scriptsEnabled}
            disabled={!!busy || !live.connected || !!live.training || !!live.recording?.isRecording}
            onChange={enabled => perform('scriptsSet', { enabled })}
          />
        )}
        <Button
          active={!!live.outputActive}
          aria-pressed={undefined}
          disabled={!live.outputActive && !connectingOutput && (!!busy || !live.connected || !!live.training || !!live.recording?.isRecording)}
          onClick={() => live.outputActive || connectingOutput ? perform('outputStop') : perform('scriptsSet', { enabled: true })}
        >
          <Icon name="power" size={17} />{live.outputActive ? 'Stop controller' : connectingOutput ? 'Cancel connection' : 'Start controller'}
        </Button>
      </div>
    </div>

    {!state.directXbox && !state.driverAvailable && <Notice tone="warning" title="One-time device setup">Open Settings to install the virtual device driver before connecting output.</Notice>}
    {state.directXbox && !state.driverAvailable && <Notice tone="warning" title="PC games need the virtual controller">The controller and scripts can run now. To send them to games and apps on this PC, install the virtual device driver in Settings.</Notice>}
    {live.training && <Notice tone="warning">Gameplay training is recording manual input. Finish that clip before changing controller profiles or scripts.</Notice>}

    <Tabs
      value={tab}
      onChange={next => { if (next !== tab) transition(() => setTab(next)); }}
      ariaLabel="Controls workspace"
      items={[
        { id: 'mapping', label: 'Button Mapping' },
        { id: 'lua', label: 'Scripts', count: profile.luaScripts?.length || 0 },
        { id: 'packs', label: 'Add-ons' },
        { id: 'input', label: 'Device & Input' },
        { id: 'accessibility', label: 'Accessibility' },
      ]}
    />

    {tab === 'packs' && <GamePacks state={state} status={live} command={command} />}
    {tab === 'mapping' && <MappingEditor state={state} status={live} command={command} openScript={id => transition(() => { setEditScriptId(id); setTab('lua'); })} />}
    {tab === 'lua' && <LuaEditor state={state} status={live} command={command} initialId={editScriptId} />}
    {tab === 'input' && <InputResponse state={state} status={live} command={command} perform={perform} busyAction={busy} />}
    {tab === 'accessibility' && <AccessibilityTab state={state} status={live} command={command} />}

    <Modal
      open={!!profileAction}
      onClose={() => { if (!profileBusy) setProfileAction(''); }}
      title={profileAction === 'profileCreate' ? 'Create controller profile' : profileAction === 'profileDuplicate' ? 'Duplicate controller profile' : 'Rename controller profile'}
      description="Give it a name you will recognize when you come back."
      footer={<>
        <Button disabled={profileBusy} onClick={() => setProfileAction('')}>Cancel</Button>
        <Button variant="primary" busy={profileBusy} disabled={!profileName.trim()} onClick={() => void saveName()}>Save profile</Button>
      </>}
    >
      <Field label="Profile name">
        <Input autoFocus maxLength={80} value={profileName} onChange={event => setProfileName(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') void saveName(); }} />
      </Field>
    </Modal>

    <ConfirmDialog
      open={deleteProfile}
      onClose={() => setDeleteProfile(false)}
      title="Delete this controller profile?"
      description={`“${profile.name}” and its saved mappings and Lua scripts will be removed.`}
      confirmLabel="Delete profile"
      onConfirm={() => command('profileDelete', { id: profile.id })}
    />

    <DiscardDialog open={nextAction !== null} onKeep={() => setNextAction(null)} onDiscard={() => {
      const action = nextAction; setNextAction(null); action?.();
    }} />
  </div>;
}

import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ControllerPage } from './ControllerPage';
import { previewState } from '../api';
afterEach(cleanup);
const scriptId='3570fa0f-f77f-4a50-9309-2fc6a239fce2';
const setup = () => { const state=structuredClone(previewState.controller); state.activeProfile.luaScripts=[{id:scriptId,name:'Test input',source:'wait(80)'}] as any; return state; };

const actions=()=>within(screen.getByRole('group',{name:'What should it do?'}));
const action=(name:RegExp)=>actions().getByRole('button',{name});

describe('controller workflows', () => {
  it('detects a switch, rejects duplicate and unrelated keys and saves only on request', async () => {
    const state = setup(), command = vi.fn()
      .mockResolvedValueOnce({ deviceId: 'pedal', key: 'F13' })
      .mockResolvedValueOnce({ deviceId: 'pedal', key: 'F13' })
      .mockResolvedValueOnce({ deviceId: 'other', key: 'Space' })
      .mockResolvedValue(null);
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    const detect = screen.getByRole('button', { name: 'Detect switch' });
    fireEvent.click(detect);
    const enable = await screen.findByLabelText('Enable gameplay switches') as HTMLInputElement;
    expect(enable.checked).toBe(false);
    expect(command).toHaveBeenCalledWith('gameSwitchDetect');
    fireEvent.click(detect);
    await screen.findByText(/F13 is already assigned/);
    fireEvent.click(detect);
    await screen.findByText(/different device/);
    fireEvent.click(enable);
    expect(command).toHaveBeenCalledTimes(3);
    fireEvent.click(screen.getByRole('button', { name: 'Save switch assignments' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('gameSwitchSave', {
      settings: { enabled: true, deviceId: 'pedal', bindings: [{ key: 'F13', control: 'a' }] }
    }));
  });

  it('supports switch-only start, discard, removal and recording locks', async () => {
    const state = { ...setup(), selectedDeviceId: '', gameSwitches: { enabled: true, deviceId: 'pedal', bindings: [{ key: 'Space', control: 'b' }] } };
    const status = { ...state.status, connected: true, switchesConnected: true, selectedDeviceId: '', outputActive: false };
    const command = vi.fn().mockResolvedValue(null);
    const { rerender } = render(<ControllerPage state={state} status={status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    expect((screen.getByRole('button', { name: 'Start controller' }) as HTMLButtonElement).disabled).toBe(false);
    const remove = () => screen.getByRole('button', { name: 'Remove Space' });
    fireEvent.click(remove());
    fireEvent.click(screen.getByRole('button', { name: 'Discard switch edits' }));
    expect(remove()).toBeTruthy();
    rerender(<ControllerPage state={state} status={{ ...status, training: true }} command={command} />);
    expect((remove() as HTMLButtonElement).disabled).toBe(true);
    rerender(<ControllerPage state={state} status={status} command={command} />);
    fireEvent.click(remove());
    fireEvent.click(screen.getByRole('button', { name: 'Save switch assignments' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('gameSwitchSave', { settings: { enabled: false, deviceId: '', bindings: [] } }));
  });
  it('has one Scripts page, opens mapped Lua directly and has no sequence editors or built-in choices', async () => {
    const state=setup(), command=vi.fn(async(action:string)=>action==='luaGet'?{id:scriptId,name:'Test input',source:'wait(80)'}:null);
    (state.activeProfile.bindings.find((binding:any)=>binding.control==='largeRight') as any).script='lua';
    (state.activeProfile.bindings.find((binding:any)=>binding.control==='largeRight') as any).luaScriptId=scriptId;
    render(<ControllerPage state={state} status={state.status} command={command}/>);
    expect(screen.queryByRole('tab',{name:/Sequences/})).toBeNull();
    expect(screen.queryByRole('option',{name:/Timed|Alternating|Moving|Two-stage/})).toBeNull();
    fireEvent.click(screen.getByRole('button',{name:'Edit script'}));
    expect((await screen.findByLabelText('Lua source') as HTMLTextAreaElement).value).toBe('wait(80)');
    expect(command).toHaveBeenCalledWith('luaGet',{id:scriptId});
    expect(screen.queryByText('Built-in sequences')).toBeNull();
    expect(screen.queryByLabelText('Hold down')).toBeNull();
    expect(command.mock.calls.some(([action])=>['outputStart','scriptsSet'].includes(action))).toBe(false);
  });
  it('assigns the built-in shot review to a chosen control without adding a script by hand', async () => {
    const reviewId='6f0c1f7e-3f5b-4d0e-9a53-5b1f8a2c7d10';
    const state={...setup(),builtInScripts:[{id:reviewId,name:'Re-examine last shot'}]}, command=vi.fn().mockResolvedValue(null);
    const { rerender }=render(<ControllerPage state={state} status={state.status} command={command}/>);
    fireEvent.click(screen.getByRole('button',{name:/^Large left paddle:/}));
    expect(screen.getByText('Built into Studio')).toBeTruthy();
    fireEvent.click(action(/^Re-examine last shot/));
    expect(screen.queryByRole('button',{name:'Edit script'})).toBeNull();
    await waitFor(()=>expect(command).toHaveBeenCalledWith('bindingSave',expect.objectContaining({control:'largeLeft',script:'lua',luaScriptId:reviewId})));
    // Once the profile has it, it is listed with the player's own scripts only.
    const saved=structuredClone(state); saved.activeProfile.luaScripts.push({id:reviewId,name:'Re-examine last shot'} as any);
    rerender(<ControllerPage state={saved} status={state.status} command={command}/>);
    expect(screen.queryByText('Built into Studio')).toBeNull();
  });
  it('saves captured controller input directly as Lua and opens it without a recording editor', async () => {
    const state=setup(), saved={id:'7c79ba32-2222-4444-a111-45b238950fa1',name:'Captured action',source:'output.replay(80, "RightY", [[\n0,-32768\n]])'};
    const status={...state.status,recording:{isRecording:false,pending:{durationMs:80,frameCount:1}}};
    const command=vi.fn(async(action:string)=>action==='recordSave'?saved:null);
    render(<ControllerPage state={state} status={status} command={command}/>);
    fireEvent.click(screen.getByRole('tab',{name:/^Scripts/}));
    fireEvent.click(screen.getByRole('button',{name:'Record input'}));
    fireEvent.change(screen.getByLabelText('Script name'),{target:{value:'Captured action'}});
    fireEvent.click(screen.getByRole('button',{name:'Save as Lua script'}));
    await waitFor(()=>expect(command).toHaveBeenCalledWith('recordSave',{name:'Captured action'}));
    expect((await screen.findByLabelText('Lua source') as HTMLTextAreaElement).value).toBe(saved.source);
    expect(screen.queryByRole('dialog',{name:'Record controller input'})).toBeNull();
    expect(screen.queryByLabelText('Hold down')).toBeNull();
  });
  it('keeps feedback opt-in, saves independent channel levels and requires saving before a test cue', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue({ queued: true });
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    expect((screen.getByLabelText('Audio cues') as HTMLInputElement).checked).toBe(false);
    expect((screen.getByRole('button', { name: 'Test feedback' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByLabelText('Audio cues')); fireEvent.click(screen.getByLabelText('Controller pulses'));
    fireEvent.change(screen.getByLabelText('Cue volume'), { target: { value: '30' } });
    fireEvent.change(screen.getByLabelText('Pulse intensity'), { target: { value: '20' } });
    expect((screen.getByRole('button', { name: 'Test feedback' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Save feedback preferences' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('feedbackSave', { settings: { audioEnabled: true, hapticsEnabled: true, volume: .3, strength: .2 } }));
    await screen.findByText('Feedback preferences saved.');
    fireEvent.click(screen.getByRole('button', { name: 'Test feedback' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('feedbackTest'));
  });
  it('saves independent smoothing settings without losing unsaved sticky choices', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    expect((screen.getByLabelText('Left stick smoothing') as HTMLInputElement).value).toBe('0');
    fireEvent.click(screen.getByLabelText('B button'));
    fireEvent.change(screen.getByLabelText('Left stick smoothing'), { target: { value: '25' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save smoothing' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('smoothingSave', { settings: { leftTimeConstantMs: 25, rightTimeConstantMs: 0 } }));
    await screen.findByText('Stick smoothing saved.');
    expect((screen.getByLabelText('B button') as HTMLInputElement).checked).toBe(true);
    fireEvent.click(screen.getByRole('tab', { name: 'Button Mapping' }));
    expect(screen.getByRole('dialog', { name: 'Discard unsaved changes?' })).toBeTruthy();
  });
  it('keeps sticky edits through status updates and guards navigation until saved or discarded', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    const { rerender } = render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    fireEvent.click(screen.getByLabelText('A button'));
    rerender(<ControllerPage state={structuredClone(state)} status={{ ...state.status, meanPollMs: 4 }} command={command} />);
    expect((screen.getByLabelText('A button') as HTMLInputElement).checked).toBe(true);
    fireEvent.click(screen.getByRole('tab', { name: 'Button Mapping' }));
    expect(screen.getByRole('dialog', { name: 'Discard unsaved changes?' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save sticky controls' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('stickySave', { controls: ['a'] }));
    await screen.findByText('Sticky controls saved. Release the controls before pressing to latch.');
    fireEvent.click(screen.getByRole('tab', { name: 'Button Mapping' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });
  it('preserves a rejected sticky draft and prevents changes while recording', async () => {
    const state = setup(), command = vi.fn().mockRejectedValue(new Error('Finish the recording first.'));
    const { rerender } = render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Accessibility' }));
    fireEvent.click(screen.getByLabelText('Left trigger'));
    fireEvent.click(screen.getByRole('button', { name: 'Save sticky controls' }));
    await screen.findByText('Finish the recording first.');
    expect((screen.getByLabelText('Left trigger') as HTMLInputElement).checked).toBe(true);
    rerender(<ControllerPage state={state} status={{ ...state.status, recording: { isRecording: true } }} command={command} />);
    expect((screen.getByLabelText('Left trigger') as HTMLInputElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: 'Save sticky controls' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('never starts output or sequences while opening or changing workspaces', () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Device & Input' }));
    expect(command).not.toHaveBeenCalled();
    expect((screen.getByRole('button', { name: 'Start controller' }) as HTMLButtonElement).disabled).toBe(true);
  });
  it('starts output and mapped scripts with one action, and keeps pausing scripts separate from stopping the controller', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    const { rerender } = render(<ControllerPage state={state} status={{ ...state.status, connected: true, outputActive: false }} command={command} />);
    expect(screen.getByRole('button', { name: 'Start controller' }).getAttribute('data-state')).toBe('off');
    expect(screen.queryByLabelText('Run scripts')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Start controller' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('scriptsSet', { enabled: true }));
    expect(command.mock.calls.some(([action]) => action === 'outputStart')).toBe(false);
    rerender(<ControllerPage state={state} status={{ ...state.status, connected: true, outputActive: true, scriptsEnabled: true }} command={command} />);
    expect(screen.getByRole('button', { name: 'Stop controller' }).getAttribute('data-state')).toBe('on');
    fireEvent.click(screen.getByLabelText('Run scripts'));
    await waitFor(() => expect(command).toHaveBeenCalledWith('scriptsSet', { enabled: false }));
    fireEvent.click(screen.getByRole('button', { name: 'Stop controller' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('outputStop', undefined));
  });
  it('remembers automatic start without starting the controller now, and explains a failed automatic start', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null), label = 'Start automatically when connected';
    const { rerender } = render(<ControllerPage state={state} status={{ ...state.status, connected: true }} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Device & Input' }));
    expect((screen.getByLabelText(label) as HTMLInputElement).checked).toBe(false);
    fireEvent.click(screen.getByLabelText(label));
    await waitFor(() => expect(command.mock.calls).toEqual([['autoConnectSet', { enabled: true }]]));
    rerender(<ControllerPage state={{ ...state, autoConnect: true }} status={{ ...state.status, connected: true, autoConnectError: 'The controller could not start by itself: Driver missing.' }} command={command} />);
    expect((screen.getByLabelText(label) as HTMLInputElement).checked).toBe(true);
    expect(screen.getByText('The controller could not start by itself: Driver missing.')).toBeTruthy();
    await waitFor(() => expect((screen.getByLabelText(label) as HTMLInputElement).disabled).toBe(false));
    fireEvent.click(screen.getByLabelText(label));
    await waitFor(() => expect(command).toHaveBeenLastCalledWith('autoConnectSet', { enabled: false }));
  });
  it('offers to hide the original controller only when HidHide is installed, and explains a failure', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null), label = 'Hide it from other apps while started';
    const { rerender } = render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Device & Input' }));
    expect((screen.getByLabelText(label) as HTMLInputElement).disabled).toBe(true);
    rerender(<ControllerPage state={{ ...state, canHideController: true }} status={{ ...state.status, hideControllerError: 'HidHide is in use.' }} command={command} />);
    fireEvent.click(screen.getByLabelText(label));
    await waitFor(() => expect(command.mock.calls).toEqual([['hideControllerSet', { enabled: true }]]));
    expect(screen.getByText('HidHide is in use.')).toBeTruthy();
  });
  it('saves a mapping with one click, shows it at once and undoes it', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    render(<ControllerPage state={state} status={{ ...state.status, connected: true }} command={command} />);
    expect(action(/^Normal input/).getAttribute('aria-pressed')).toBe('true');
    fireEvent.click(action(/^Test input/));
    expect(action(/^Test input/).getAttribute('aria-pressed')).toBe('true');
    expect(screen.getByRole('button', { name: 'Large right paddle: Test input' })).toBeTruthy();
    await waitFor(() => expect(command).toHaveBeenCalledWith('bindingSave', expect.objectContaining({ control: 'largeRight', script: 'lua', luaScriptId: scriptId, enabled: true })));
    fireEvent.click(await screen.findByRole('button', { name: 'Undo' }));
    await waitFor(() => expect(command).toHaveBeenLastCalledWith('bindingSave', expect.objectContaining({ control: 'largeRight', script: 'passthrough' })));
    expect(await screen.findByText('Undone.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull();
    expect(action(/^Normal input/).getAttribute('aria-pressed')).toBe('true');
    // The chosen action is already saved, so clicking it again changes nothing.
    fireEvent.click(action(/^Normal input/));
    expect(command).toHaveBeenCalledTimes(2);
  });
  it('sends quick changes in order and keeps the last one while Studio catches up', async () => {
    const state = setup(), done: (() => void)[] = [];
    const command = vi.fn(() => new Promise<null>(resolve => { done.push(() => resolve(null)); }));
    const view = render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(action(/^Test input/));
    fireEvent.click(screen.getByLabelText('Use this mapping'));
    await waitFor(() => expect(command).toHaveBeenCalledTimes(1));
    const first = structuredClone(state);
    Object.assign(first.activeProfile.bindings.find((item: any) => item.control === 'largeRight') as any, { script: 'lua', luaScriptId: scriptId });
    view.rerender(<ControllerPage state={first} status={state.status} command={command} />);
    expect((screen.getByLabelText('Use this mapping') as HTMLInputElement).checked).toBe(false);
    await act(async () => { done[0](); });
    expect(command).toHaveBeenLastCalledWith('bindingSave', expect.objectContaining({ control: 'largeRight', luaScriptId: scriptId, enabled: false }));
    await act(async () => { done[1](); });
  });
  it('puts the old mapping back and explains when Studio rejects a change', async () => {
    const state = setup(), command = vi.fn().mockRejectedValue(new Error('Finish training first'));
    render(<ControllerPage state={state} status={{ ...state.status, connected: true }} command={command} />);
    fireEvent.click(action(/^Test input/));
    expect(await screen.findByText('Finish training first')).toBeTruthy();
    expect(action(/^Normal input/).getAttribute('aria-pressed')).toBe('true');
    expect(screen.getByRole('button', { name: 'Large right paddle: Normal input' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull();
  });
  it('selects a control by pressing it only when asked and only while Studio is in front', () => {
    const state = setup(), focus = vi.spyOn(document, 'hasFocus').mockReturnValue(true);
    const controls = [{ id: 'a', mask: 4096 }, { id: 'smallLeft', mask: 0x40000 }] as any;
    const page = (visibleControls: number) => <ControllerPage state={{ ...state, controls }} status={{ ...state.status, connected: true, visibleControls }} command={vi.fn()} />;
    const view = render(page(0)), heading = (name: string) => screen.queryByRole('heading', { name });
    view.rerender(page(4096));
    expect(heading('Large right paddle')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Select by pressing' }));
    expect(heading('Large right paddle')).toBeTruthy();
    view.rerender(page(4096 | 0x40000));
    expect(heading('Small left paddle')).toBeTruthy();
    focus.mockReturnValue(false);
    view.rerender(page(0)); view.rerender(page(4096));
    expect(heading('Small left paddle')).toBeTruthy();
    focus.mockRestore();
  });
  it('keeps showing an assigned add-on action that is no longer available', () => {
    const state = setup();
    Object.assign(state.activeProfile.bindings.find((item: any) => item.control === 'largeRight') as any, { script: 'pluginAction', pluginId: 'gone', pluginActionId: 'old-action' });
    render(<ControllerPage state={state} status={state.status} command={vi.fn()} />);
    expect(action(/^old-action/).getAttribute('aria-pressed')).toBe('true');
    expect(screen.getByText(/This action is not available/)).toBeTruthy();
  });
  it('offers a search once there are many actions', () => {
    const state = setup();
    state.activeProfile.luaScripts = Array.from({ length: 12 }, (_, index) => ({ id: 'script-' + index, name: 'Script ' + String.fromCharCode(65 + index), source: 'wait(1)' })) as any;
    render(<ControllerPage state={state} status={state.status} command={vi.fn()} />);
    fireEvent.change(screen.getByLabelText('Search actions'), { target: { value: 'script c' } });
    expect(actions().getAllByRole('button').map(item => item.textContent)).toEqual(['Script C']);
    fireEvent.change(screen.getByLabelText('Search actions'), { target: { value: 'nothing like this' } });
    expect(screen.getByText('No actions match your search.')).toBeTruthy();
  });
  it('locks mappings while a training clip is recorded', () => {
    const state = setup();
    render(<ControllerPage state={state} status={{ ...state.status, training: true }} command={vi.fn()} />);
    expect((action(/^Test input/) as HTMLButtonElement).disabled).toBe(true);
  });
  it('numbers the paddles as printed on the Elite controller', () => {
    const state = setup();
    const view = (paddlePulse: number, lastPaddles: string) => <ControllerPage state={state} command={vi.fn().mockResolvedValue(null)}
      status={{ ...state.status, connected: true, outputActive: false, supportsEliteKeypad: true, paddlePulse, lastPaddles } as any} />;
    const { rerender } = render(view(0, ''));
    const paddles = within(screen.getByRole('group', { name: 'Paddles' })).getAllByRole('button');
    expect(paddles.map(item => item.textContent!.slice(0, 2) + ' ' + item.getAttribute('aria-label')!.split(' paddle')[0]))
      .toEqual(['P1 Small right', 'P2 Large right', 'P3 Small left', 'P4 Large left']);
    fireEvent.click(screen.getByRole('tab', { name: 'Device & Input' }));
    fireEvent.click(screen.getByRole('button', { name: 'Check paddles' }));
    ['SmallRight', 'LargeRight', 'SmallLeft', 'LargeLeft'].forEach((paddle, index) => {
      expect(screen.getByRole('heading', { name: new RegExp('^Press P' + (index + 1)) })).toBeTruthy();
      rerender(view(index + 1, paddle));
    });
    expect(screen.getByText('All four paddles work.')).toBeTruthy();
  });
  it('saves stick deadzones from the sliders', async () => {
    const state = setup(), command = vi.fn().mockResolvedValue(null);
    render(<ControllerPage state={{ ...state, deadzone: { leftPercent: 5, rightPercent: 5 } }} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Device & Input' }));
    fireEvent.change(screen.getByLabelText('Left stick deadzone'), { target: { value: '8.5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save deadzones' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('deadzoneSave', { leftPercent: 8.5, rightPercent: 5 }));
    expect(await screen.findByText('Stick deadzones saved.')).toBeTruthy();
  });
  it('assigns a plugin vision trigger and plugin Lua script from their plugin group', async () => {
    const quickId = '7a4e1c01-27aa-4c0b-8b1d-000000000001';
    const state = {
      ...setup(),
      pluginActions: [
        { pluginId: 'sample-vision-addon', pluginName: 'Sample Vision', id: 'assisted-shot', label: 'Assisted Shot', kind: 'visionTrigger', description: 'Triggers vision assistance.' },
        { pluginId: 'sample-script-addon', pluginName: 'Sample Scripts', id: 'quick-action', label: 'Quick Action', kind: 'luaScript', luaScriptId: quickId, description: 'Runs quick action.' },
      ],
    };
    const command = vi.fn().mockResolvedValue(null);
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('button', { name: /^A button:/ }));
    expect(screen.getByRole('group', { name: 'Sample Vision' })).toBeTruthy();
    fireEvent.click(action(/^Assisted Shot/));
    expect(screen.queryByRole('button', { name: 'Edit script' })).toBeNull();
    expect(screen.queryByLabelText('Replace the physical press')).toBeNull();
    await waitFor(() => expect(command).toHaveBeenCalledWith('bindingSave', expect.objectContaining({
      control: 'a', script: 'pluginAction', pluginId: 'sample-vision-addon', pluginActionId: 'assisted-shot', enabled: true,
    })));
    fireEvent.click(action(/^Quick Action/));
    expect(screen.queryByRole('button', { name: 'Edit script' })).toBeNull();
    await waitFor(() => expect(command).toHaveBeenCalledWith('bindingSave', expect.objectContaining({
      control: 'a', script: 'lua', luaScriptId: quickId, enabled: true,
    })));
  });

  it('keeps setup deletion deliberate and disables deleting the last setup', async () => {
    const state = setup(), command = vi.fn();
    render(<ControllerPage state={state} status={state.status} command={command} />);
    fireEvent.pointerDown(screen.getByRole('button', { name: 'Controller profile actions' }));
    fireEvent.click(screen.getByRole('button', { name: 'Controller profile actions' }));
    const deleteItem = await screen.findByRole('menuitem', { name: 'Delete profile' });
    expect(deleteItem.hasAttribute('data-disabled')).toBe(true);
    expect(command).not.toHaveBeenCalled();
  });



});

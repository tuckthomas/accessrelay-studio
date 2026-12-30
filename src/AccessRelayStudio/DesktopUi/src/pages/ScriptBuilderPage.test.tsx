import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ScriptBuilderPage } from './ScriptBuilderPage';
import { previewState } from '../api';
import { buildChainedLua, parseChainedLua } from './scriptChain';

afterEach(cleanup);

function makeState(luaScripts: any[] = []) {
  const state = structuredClone(previewState.controller);
  state.activeProfile.luaScripts = luaScripts;
  state.pluginActions = [
    {
      pluginId: 'sample-scripts',
      pluginName: 'Sample Scripts',
      id: 'micro-step',
      label: 'Micro Step',
      kind: 'luaScript',
      luaScriptId: '7a4e1c01-27aa-4c0b-8b1d-000000000001',
      source: 'output.axis("RightX", -100)\nwait(tuning.get("flick-ms"))\noutput.clear()',
      tuning: { 'flick-ms': 40 },
    },
    {
      pluginId: 'sample-vision',
      pluginName: 'Sample Vision',
      id: 'assisted-action',
      label: 'Assisted Action',
      kind: 'visionTrigger',
      description: 'Triggers vision assistance.',
    },
  ];
  return state;
}

describe('ScriptBuilderPage', () => {
  it('saves ordered Soundboard clips by ID and restores repeated steps', async () => {
    const state = makeState();
    const sound = { id: '894cfe10-363b-4cde-b13e-f7c1a8fc220a', name: 'Duck Quack' };
    const command = vi.fn(async (action: string, args: any) => {
      if (action === 'luaValidate') return { valid: true };
      if (action === 'luaSave') return { script: args.script, id: 'saved' };
    });
    const bell = { id: '7af28174-f04b-4aab-9166-f16db26bff73', name: 'Bell' };
    render(<ScriptBuilderPage sounds={[sound, bell]} state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getAllByRole('button', { name: 'New macro' })[0]);
    fireEvent.change(screen.getByLabelText('Macro name'), { target: { value: 'Paddle sound' } });
    for (const clip of [sound, bell, sound])
      fireEvent.click(screen.getByRole('button', { name: 'Add sound ' + clip.name }));
    fireEvent.click(screen.getByRole('button', { name: 'Save macro' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('luaSave', expect.anything()));
    const source = command.mock.calls.find(([key]) => key === 'luaSave')![1].script.source;
    expect(source).toContain(`action.sound("${sound.id}")`);
    expect(parseChainedLua(source, [], [])).toEqual([sound, bell, sound].map(clip => ({
      kind: 'sound', soundId: clip.id, label: clip.name, waitAfterMs: 0,
    })));
  });

  it('chains a plugin Lua script and a plugin vision trigger, saves via luaSave, and reopens as editable steps', async () => {
    const savedId = '8b5f2d01-27aa-4c0b-8b1d-000000000001';
    let savedScript: any = null;
    const command = vi.fn(async (action: string, args: any) => {
      if (action === 'luaValidate') return { valid: true };
      if (action === 'luaSave') {
        savedScript = { ...args.script, id: savedId };
        return { message: 'Saved', id: savedId, script: savedScript };
      }
      if (action === 'luaGet') return savedScript;
      return null;
    });

    const state = makeState([{ id: '7a4e1c01-27aa-4c0b-8b1d-000000000001', name: 'Installed standalone script' }]);
    const { rerender } = render(<ScriptBuilderPage state={state} status={state.status} command={command} />);

    expect(screen.queryByText('Installed standalone script')).toBeNull();
    fireEvent.click(screen.getAllByRole('button', { name: 'New macro' })[0]);
    fireEvent.change(screen.getByLabelText('Macro name'), { target: { value: 'Step + Assist' } });
    fireEvent.click(screen.getByRole('button', { name: 'Add Micro Step' }));
    fireEvent.click(screen.getByRole('button', { name: 'Add Assisted Action' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save macro' }));

    await waitFor(() => expect(command).toHaveBeenCalledWith('luaValidate', expect.any(Object)));
    await waitFor(() => expect(command).toHaveBeenCalledWith('luaSave', expect.objectContaining({
      script: expect.objectContaining({
        name: 'Step + Assist',
        tuning: expect.objectContaining({ 'flick-ms': 40 }),
        source: expect.stringContaining('action.trigger("sample-vision", "assisted-action", true)'),
      }),
    })));

    const parsed = parseChainedLua(savedScript.source, state.pluginActions, []);
    expect(parsed).toHaveLength(2);
    expect(parsed?.[0].kind).toBe('pluginLua');
    expect(parsed?.[1].kind).toBe('pluginTrigger');

    // Reopen saved macro from list
    const updatedState = makeState([{ id: savedId, name: 'Step + Assist', referencedPluginActions: [{ pluginId: 'sample-vision', actionId: 'assisted-action' }] }]);
    rerender(<ScriptBuilderPage state={updatedState} status={updatedState.status} command={command} />);
    fireEvent.click(screen.getByText('Step + Assist'));
    await waitFor(() => expect(screen.getByLabelText('Macro name')).toHaveProperty('value', 'Step + Assist'));
    expect(screen.getByRole('list', { name: 'Macro chain steps' })).toBeTruthy();
  });

  it('opens the existing controller recorder modal from Record input', () => {
    const state = makeState();
    render(<ScriptBuilderPage state={state} status={state.status} command={vi.fn()} />);
    fireEvent.click(screen.getAllByRole('button', { name: 'Record input' })[0]);
    expect(screen.getByRole('dialog', { name: 'Record controller input' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Start recording' })).toBeTruthy();
  });

  it('opens a saved macro whose action moved to another add-on', () => {
    const { source } = buildChainedLua([{ kind: 'pluginLua', pluginId: 'old', pluginName: 'Old', actionId: 'stop', label: 'Stop', source: 'wait(1)', waitAfterMs: 5 }]);
    const moved = { pluginId: 'new', pluginName: 'New', formerPluginId: 'old', id: 'stop', label: 'Stop', kind: 'luaScript', source: 'wait(2)', tuning: { x: 1 } };
    expect(parseChainedLua(source, [moved], [])).toEqual([expect.objectContaining({
      pluginId: 'new', pluginName: 'New', actionId: 'stop', source: 'wait(2)', tuning: { x: 1 }, waitAfterMs: 5,
    })]);
    expect(parseChainedLua(source, [], [])?.[0]).toMatchObject({ pluginId: 'old', pluginName: 'Old' });
  });

  it('buildChainedLua emits isolated do..end blocks and merges tuning', () => {
    const result = buildChainedLua([
      { kind: 'delay', durationMs: 25 },
      {
        kind: 'pluginLua',
        pluginId: 'p',
        pluginName: 'P',
        actionId: 'a',
        label: 'A',
        source: 'wait(tuning.get("x"))',
        tuning: { x: 15 },
        waitAfterMs: 10,
      },
    ]);
    expect(result.tuning).toEqual({ x: 15 });
    expect(result.source).toContain('wait(25)');
    expect(result.source).toContain('do\n    wait(tuning.get("x"))\nend\nwait(10)');
  });
});

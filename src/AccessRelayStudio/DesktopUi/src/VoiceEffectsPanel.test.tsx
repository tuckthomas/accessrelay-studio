// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { useState } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { VoiceEffectsPanel } from './VoiceEffectsPanel';
import { defaultSettings, type VoiceSettings } from './useLiveVoiceSettings';

let latest: VoiceSettings;
function Panel({ disabled = false }: { disabled?: boolean }) {
  const [settings, setSettings] = useState(defaultSettings);
  latest = settings;
  return <VoiceEffectsPanel settings={settings} disabled={disabled} update={setSettings} />;
}
const slider = (name: string) => screen.getByRole<HTMLInputElement>('slider', { name });
const press = (name: string) => fireEvent.click(screen.getByRole('button', { name }));

afterEach(cleanup);

describe('Voice effects', () => {
  it('shows every slider while its effect is off, and enables it with the On/Off button', () => {
    render(<Panel />);
    for (const name of ['Gate threshold', 'Compressor threshold', 'Compression ratio', 'Noise reduction amount', 'De-esser amount', 'Low cut frequency'])
      expect(slider(name).disabled, name).toBe(true);
    const gate = screen.getByRole('button', { name: 'Noise gate' });
    expect([gate.textContent, gate.getAttribute('aria-pressed')]).toEqual(['Off', 'false']);
    press('Noise gate');
    expect([gate.textContent, gate.getAttribute('aria-pressed')]).toEqual(['On', 'true']);
    expect(slider('Gate threshold').disabled).toBe(false);
    expect(latest.effects.gateThresholdDb).toBe(-45);
  });

  it('keeps the chosen level while an effect is off and restores it', () => {
    render(<Panel />);
    press('Compressor');
    fireEvent.change(slider('Compressor threshold'), { target: { value: '-30' } });
    press('Compressor');
    expect(latest.effects.compressorThresholdDb).toBe(0);
    expect(slider('Compressor threshold').value).toBe('-30');
    press('Compressor');
    expect(latest.effects.compressorThresholdDb).toBe(-30);
  });

  it('covers the other tabs, including the pair of effects that switch each other off', () => {
    render(<Panel />);
    fireEvent.click(screen.getByRole('tab', { name: 'Character' }));
    expect(slider('Robot frequency').disabled).toBe(true);
    press('Monotone');
    press('Expressive pitch');
    expect([latest.effects.monotone, latest.effects.hypertone]).toEqual([0, 0.8]);
    expect(slider('Monotone amount').disabled).toBe(true);
    fireEvent.click(screen.getByRole('tab', { name: 'Space & tone' }));
    expect(slider('Echo delay').disabled).toBe(true);
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Octave-up mode' }).disabled).toBe(true);
  });
});

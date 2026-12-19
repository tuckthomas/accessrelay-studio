import { useState, type ReactNode } from 'react';
import { Button, Field, Select, SelectOption, Slider, Tabs, Toggle } from './ui';
import { defaultEffects, defaultSettings, type VoiceEffects, type VoiceSettings } from './useLiveVoiceSettings';

type Props = { settings: VoiceSettings; disabled: boolean; update: (change: (current: VoiceSettings) => VoiceSettings) => void };

const recipes: { name: string; pitch?: number; preset?: string; effects?: Partial<VoiceEffects> }[] = [
  { name: 'Natural' }, { name: 'Warm', preset: 'warm' }, { name: 'Bright', preset: 'bright' }, { name: 'Deep', preset: 'deep' },
  { name: 'Radio', preset: 'radio' }, { name: 'Giant', pitch: -5, effects: { formantSemitones: -5 } },
  { name: 'Small character', pitch: 5, effects: { formantSemitones: 5 } },
  { name: 'Robot', effects: { robot: 0.85, robotHz: 90, distortion: 0.15 } },
  { name: 'Alien', pitch: 3, effects: { formantSemitones: -3, chorus: 0.4, phaser: 0.5 } },
  { name: 'Telephone', effects: { lowCutHz: 300, postEqDb: [0, -20, -15, 0, 2, 3, 2, -10, -20, -20] } },
  { name: 'Broadcast', preset: 'warm', effects: { lowCutHz: 80, compressorThresholdDb: -18, compressorRatio: 3, deEsser: 0.4 } },
  { name: 'Cavern', effects: { reverb: 0.6, reverbSize: 0.8, echo: 0.25, echoMs: 320 } },
  { name: 'Underwater', effects: { underwater: 0.9, chorus: 0.3, vibrato: 0.25 } },
];

export function VoiceEffectsPanel({ settings, disabled, update }: Props) {
  const [category, setCategory] = useState('cleanup');
  const [selectedPreset, setSelectedPreset] = useState('');
  const fx = settings.effects;

  function set(key: keyof VoiceEffects, value: any) {
    setSelectedPreset('');
    update(current => ({
      ...current,
      effects: {
        ...current.effects,
        [key]: value,
        ...(key === 'monotone' && value > 0 ? { hypertone: 0 } : key === 'hypertone' && value > 0 ? { monotone: 0 } : {}),
      },
    }));
  }

  function slider(key: keyof VoiceEffects, label: string, min = 0, max = 1, step = 0.01, unit = '%') {
    const value = Number(fx[key]);
    const display = unit === '%' ? Math.round(value * 100) + '%' : value.toFixed(step < 1 ? 1 : 0) + (unit ? ` ${unit}` : '');
    return <Field label={label} valueText={display}>
      <Slider disabled={disabled} min={min} max={max} step={step} value={value} aria-valuetext={display}
        onChange={event => set(key, Number(event.target.value))} />
    </Field>;
  }

  function effectCard(key: keyof VoiceEffects, label: string, initial: number, children?: ReactNode) {
    const enabled = Number(fx[key]) > 0;
    return <div className="voice-effect-card" data-active={enabled}>
      <Toggle label={label} checked={enabled} disabled={disabled} onChange={on => set(key, on ? initial : 0)} />
      {enabled && <div className="voice-effect-controls">{slider(key, `${label} amount`)}{children}</div>}
    </div>;
  }

  return <div className="voice-effects-panel">
    <div className="voice-effects-toolbar">
      <Field label="Voice preset">
        <Select value={selectedPreset} disabled={disabled} onValueChange={selectionValue => {
          const recipe = recipes[Number(selectionValue)];
          if (!recipe) return;
          setSelectedPreset(selectionValue);
          update(current => ({
            ...defaultSettings,
            preset: recipe.preset || 'clean',
            pitchSemitones: recipe.pitch || 0,
            gainDb: current.gainDb,
            muted: current.muted,
            effects: { ...defaultEffects, ...recipe.effects },
          }));
        }}>
          <SelectOption value="" disabled>Choose a starting voice</SelectOption>
          {recipes.map((recipe, index) => <SelectOption value={String(index)} key={recipe.name}>{recipe.name}</SelectOption>)}
        </Select>
      </Field>
      <Button disabled={disabled} onClick={() => {
        setSelectedPreset('');
        update(current => ({ ...defaultSettings, gainDb: current.gainDb, muted: current.muted }));
      }}>Reset effects</Button>
      <Toggle label="Bypass effects" checked={fx.bypass} onChange={value => set('bypass', value)} disabled={disabled} />
    </div>

    <div className="voice-tuning">
      <Field label="Pitch" valueText={`${settings.pitchSemitones.toFixed(1)} semitones`}>
        <Slider min="-12" max="12" step="0.1" value={settings.pitchSemitones} disabled={disabled}
          aria-valuetext={`${settings.pitchSemitones.toFixed(1)} semitones`}
          onChange={event => { setSelectedPreset(''); update(current => ({ ...current, pitchSemitones: Number(event.target.value) })); }} />
      </Field>
      {slider('formantSemitones', 'Timbre', -12, 12, 0.1, 'semitones')}
      {slider('formantStrength', 'Timbre strength')}
      {slider('mix', 'Effects mix')}
      <Field label="Output gain" valueText={`${settings.gainDb.toFixed(1)} dB`}>
        <Slider min="-18" max="12" step="0.5" value={settings.gainDb} disabled={disabled}
          aria-valuetext={`${settings.gainDb.toFixed(1)} decibels`}
          onChange={event => { setSelectedPreset(''); update(current => ({ ...current, gainDb: Number(event.target.value) })); }} />
      </Field>
    </div>

    <Tabs
      ariaLabel="Voice effect categories"
      value={category}
      onChange={setCategory}
      items={[
        { id: 'cleanup', label: 'Cleanup' },
        { id: 'character', label: 'Character' },
        { id: 'space', label: 'Space & tone' },
        { id: 'eq', label: 'Equalizer' },
      ]}
    />

    {category === 'cleanup' && (
      <div className="voice-effect-grid">
        <div className="voice-effect-card" data-active={fx.gateThresholdDb > -80}>
          <Toggle label="Noise gate" checked={fx.gateThresholdDb > -80} disabled={disabled} onChange={on => set('gateThresholdDb', on ? -45 : -80)} />
          {fx.gateThresholdDb > -80 && slider('gateThresholdDb', 'Gate threshold', -79, -10, 1, 'dB')}
        </div>
        <div className="voice-effect-card" data-active={fx.compressorThresholdDb < 0}>
          <Toggle label="Compressor" checked={fx.compressorThresholdDb < 0} disabled={disabled} onChange={on => set('compressorThresholdDb', on ? -18 : 0)} />
          {fx.compressorThresholdDb < 0 && <div className="voice-effect-controls">{slider('compressorThresholdDb', 'Compressor threshold', -48, -1, 1, 'dB')}{slider('compressorRatio', 'Compression ratio', 1, 12, 0.5, ':1')}</div>}
        </div>
        {effectCard('noiseReduction', 'Noise reduction', 0.5)}
        {effectCard('deEsser', 'De-esser', 0.5)}
        <div className="voice-effect-card" data-active={fx.lowCutHz > 0}>
          <Toggle label="Low cut" checked={fx.lowCutHz > 0} disabled={disabled} onChange={on => set('lowCutHz', on ? 80 : 0)} />
          {fx.lowCutHz > 0 && slider('lowCutHz', 'Low cut frequency', 20, 400, 1, 'Hz')}
        </div>
        <div className="voice-effect-card" data-active={fx.humHz > 0}>
          <Field label="Hum reduction" className="voice-hum-field">
            <Select value={fx.humHz} disabled={disabled} onValueChange={selectionValue => set('humHz', Number(selectionValue))}>
              <SelectOption value="0">Off</SelectOption>
              <SelectOption value="50">50 Hz</SelectOption>
              <SelectOption value="60">60 Hz</SelectOption>
            </Select>
          </Field>
        </div>
      </div>
    )}

    {category === 'character' && (
      <div className="voice-effect-grid">
        {effectCard('robot', 'Robot', 0.8, slider('robotHz', 'Robot frequency', 20, 400, 1, 'Hz'))}
        {effectCard('harmony', 'Harmony', 0.5, slider('harmonySemitones', 'Harmony interval', -12, 12, 1, 'semitones'))}
        {effectCard('detune', 'Detune', 0.4)}
        {effectCard('growl', 'Growl', 0.5)}
        {effectCard('nasal', 'Nasal', 0.4)}
        {effectCard('breathy', 'Breathy', 0.3)}
        {effectCard('monotone', 'Monotone', 0.8)}
        {effectCard('hypertone', 'Expressive pitch', 0.8)}
        {effectCard('animal', 'Animal', 0.7, slider('animalDelayMs', 'Animal onset delay', 50, 1500, 10, 'ms'))}
        {effectCard('chorus', 'Chorus', 0.4, slider('chorusHz', 'Chorus rate', 0.1, 5, 0.1, 'Hz'))}
        {effectCard('phaser', 'Phaser', 0.5)}
        {effectCard('vibrato', 'Vibrato', 0.4)}
        {effectCard('tremolo', 'Tremolo', 0.5, slider('tremoloHz', 'Tremolo rate', 0.1, 20, 0.1, 'Hz'))}
        {effectCard('gapper', 'Gapper', 0.8, slider('gapperHz', 'Gapper rate', 0.5, 30, 0.5, 'Hz'))}
        {effectCard('underwater', 'Underwater', 0.8)}
      </div>
    )}

    {category === 'space' && (
      <div className="voice-effect-grid">
        {effectCard('distortion', 'Distortion', 0.4, slider('drive', 'Distortion drive', 1, 20, 0.5, ''))}
        {effectCard('diode', 'Diode', 0.6, <Toggle label="Octave-up mode" checked={fx.octaveUp} disabled={disabled} onChange={on => set('octaveUp', on)} />)}
        <div className="voice-effect-card">
          {slider('bitDepth', 'Bit depth', 4, 16, 1, 'bits')}
          {slider('downsampleHz', 'Resample rate', 2000, 48000, 1000, 'Hz')}
        </div>
        {effectCard('echo', 'Echo', 0.3, <>{slider('echoMs', 'Echo delay', 30, 1000, 10, 'ms')}{slider('echoFeedback', 'Echo feedback', 0, 0.85, 0.01)}</>)}
        {effectCard('reverb', 'Reverb', 0.4, slider('reverbSize', 'Reverb room size'))}
      </div>
    )}

    {category === 'eq' && (
      <div className="stack">
        {(['preEqDb', 'postEqDb'] as const).map(key => (
          <div key={key} className="stack-sm">
            <div className="voice-eq-heading">
              <h3>{key === 'preEqDb' ? 'Before pitch and timbre' : 'After voice effects'}</h3>
              <Button variant="ghost" disabled={disabled} onClick={() => set(key, Array(10).fill(0))}>
                Reset {key === 'preEqDb' ? 'pre' : 'post'} EQ
              </Button>
            </div>
            <div className="voice-equalizer">
              {['31', '62', '125', '250', '500', '1k', '2k', '4k', '8k', '16k'].map((band, index) => (
                <Field key={band} label={`${band} Hz`} valueText={`${fx[key][index]} dB`}>
                  <Slider min="-20" max="20" step="1" value={fx[key][index]} disabled={disabled}
                    aria-valuetext={`${fx[key][index]} decibels`}
                    onChange={event => {
                      const value = Number(event.target.value);
                      setSelectedPreset('');
                      update(current => ({ ...current, effects: { ...current.effects, [key]: current.effects[key].map((old, at) => at === index ? value : old) } }));
                    }} />
                </Field>
              ))}
            </div>
          </div>
        ))}
      </div>
    )}
  </div>;
}

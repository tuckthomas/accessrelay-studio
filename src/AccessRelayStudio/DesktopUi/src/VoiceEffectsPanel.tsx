import { useState, type ReactNode } from 'react';
import { Button, Field, OnOffButton, Select, SelectOption, Slider, StatusText, Tabs } from './ui';
import { defaultEffects, defaultSettings, type VoiceEffects, type VoiceSettings } from './useLiveVoiceSettings';

type Props = { settings: VoiceSettings; disabled: boolean; recordingPlaying?: boolean; update: (change: (current: VoiceSettings) => VoiceSettings) => void };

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

// These effects have no separate on/off setting: this level is what turns each one off.
const offLevels: Partial<Record<keyof VoiceEffects, number>> = { gateThresholdDb: -80, compressorThresholdDb: 0 };
const offLevel = (key: keyof VoiceEffects) => offLevels[key] ?? 0;
const isOn = (effects: VoiceEffects, key: keyof VoiceEffects) => Number(effects[key]) !== offLevel(key);

export function VoiceEffectsPanel({ settings, disabled, recordingPlaying, update }: Props) {
  const [category, setCategory] = useState('cleanup');
  const [selectedPreset, setSelectedPreset] = useState('');
  // The level each effect had when it was last on, shown while it is off and restored with it.
  const [lastLevels, setLastLevels] = useState<Partial<Record<keyof VoiceEffects, number>>>({});
  const fx = settings.effects;
  const inactive = recordingPlaying ? 'Playback uses the effects captured during recording. Use Try this voice or record a new take to hear changes.'
    : settings.muted ? 'Voice is muted. Unmute to hear changes.'
    : fx.bypass ? 'Bypass effects is on. Turn it off to hear changes.'
    : fx.mix === 0 ? 'Effects mix is at 0%. Raise it to hear the effects.' : '';

  function set(key: keyof VoiceEffects, value: any) {
    setSelectedPreset('');
    const turnedOff = key === 'monotone' && value > 0 ? 'hypertone' : key === 'hypertone' && value > 0 ? 'monotone'
      : value === offLevel(key) ? key : null;
    if (turnedOff && isOn(fx, turnedOff)) setLastLevels(levels => ({ ...levels, [turnedOff]: Number(fx[turnedOff]) }));
    update(current => ({
      ...current,
      effects: {
        ...current.effects,
        [key]: value,
        ...(key === 'monotone' && value > 0 ? { hypertone: 0 } : key === 'hypertone' && value > 0 ? { monotone: 0 } : {}),
      },
    }));
  }

  function slider(key: keyof VoiceEffects, label: string, min = 0, max = 1, step = 0.01, unit = '%', off = false, value = Number(fx[key])) {
    const display = unit === '%' ? Math.round(value * 100) + '%' : value.toFixed(step < 1 ? 1 : 0) + (unit ? ` ${unit}` : '');
    return <Field label={label} valueText={display}>
      <Slider disabled={disabled || off} min={min} max={max} step={step} value={value} aria-valuetext={display}
        onChange={event => set(key, Number(event.target.value))} />
    </Field>;
  }

  function effectCard(key: keyof VoiceEffects, label: string, initial: number, children?: (off: boolean) => ReactNode,
    level: { label: string; min: number; max: number; step: number; unit: string } = { label: `${label} amount`, min: 0.01, max: 1, step: 0.01, unit: '%' }) {
    const enabled = isOn(fx, key), resumeAt = lastLevels[key] ?? initial;
    return <div className="voice-effect-card" data-active={enabled}>
      <OnOffButton label={label} checked={enabled} disabled={disabled} onChange={on => set(key, on ? resumeAt : offLevel(key))} />
      <div className="voice-effect-controls">
        {slider(key, level.label, level.min, level.max, level.step, level.unit, !enabled, enabled ? Number(fx[key]) : resumeAt)}
        {children?.(!enabled)}
      </div>
    </div>;
  }

  return <div className="voice-effects-panel">
    <div className="voice-effects-toolbar">
      <Field label="Voice preset">
        <Select value={selectedPreset} disabled={disabled} onValueChange={selectionValue => {
          const recipe = recipes[Number(selectionValue)];
          if (!recipe) return;
          setSelectedPreset(selectionValue);
          setLastLevels({});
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
        setLastLevels({});
        update(current => ({ ...defaultSettings, gainDb: current.gainDb, muted: current.muted }));
      }}>Reset effects</Button>
      <OnOffButton label="Bypass effects" checked={fx.bypass} onChange={value => set('bypass', value)} disabled={disabled} />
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

    {inactive && <StatusText>{inactive}</StatusText>}
    <Tabs
      ariaLabel="Voice effect categories"
      value={category}
      onChange={setCategory}
      items={[
        { id: 'cleanup', label: 'Cleanup' },
        { id: 'character', label: 'Character' },
        { id: 'space', label: 'Space & Tone' },
        { id: 'eq', label: 'Equalizer' },
      ]}
    />

    {category === 'cleanup' && (
      <div className="voice-effect-grid">
        {effectCard('gateThresholdDb', 'Noise gate', -45, undefined, { label: 'Gate threshold', min: -79, max: -10, step: 1, unit: 'dB' })}
        {effectCard('compressorThresholdDb', 'Compressor', -32, off => slider('compressorRatio', 'Compression ratio', 1, 12, 0.5, ':1', off),
          { label: 'Compressor threshold', min: -48, max: -1, step: 1, unit: 'dB' })}
        {effectCard('noiseReduction', 'Noise reduction', 0.5)}
        {effectCard('deEsser', 'De-esser', 0.5)}
        {effectCard('lowCutHz', 'Low cut', 80, undefined, { label: 'Low cut frequency', min: 20, max: 400, step: 1, unit: 'Hz' })}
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
        {effectCard('robot', 'Robot', 0.8, off => slider('robotHz', 'Robot frequency', 20, 400, 1, 'Hz', off))}
        {effectCard('harmony', 'Harmony', 0.5, off => slider('harmonySemitones', 'Harmony interval', -12, 12, 1, 'semitones', off))}
        {effectCard('detune', 'Detune', 0.4)}
        {effectCard('growl', 'Growl', 0.5)}
        {effectCard('nasal', 'Nasal', 0.4)}
        {effectCard('breathy', 'Breathy', 0.3)}
        {effectCard('monotone', 'Monotone', 0.8)}
        {effectCard('hypertone', 'Expressive pitch', 0.8)}
        {effectCard('animal', 'Animal', 0.7, off => slider('animalDelayMs', 'Animal onset delay', 50, 1500, 10, 'ms', off))}
        {effectCard('chorus', 'Chorus', 0.4, off => slider('chorusHz', 'Chorus rate', 0.1, 5, 0.1, 'Hz', off))}
        {effectCard('phaser', 'Phaser', 0.5)}
        {effectCard('vibrato', 'Vibrato', 0.4)}
        {effectCard('tremolo', 'Tremolo', 0.5, off => slider('tremoloHz', 'Tremolo rate', 0.1, 20, 0.1, 'Hz', off))}
        {effectCard('gapper', 'Gapper', 0.8, off => slider('gapperHz', 'Gapper rate', 0.5, 30, 0.5, 'Hz', off))}
        {effectCard('underwater', 'Underwater', 0.8)}
      </div>
    )}

    {category === 'space' && (
      <div className="voice-effect-grid">
        {effectCard('distortion', 'Distortion', 0.4, off => slider('drive', 'Distortion drive', 1, 20, 0.5, '', off))}
        {effectCard('diode', 'Diode', 0.6, off => <OnOffButton label="Octave-up mode" checked={fx.octaveUp} disabled={disabled || off} onChange={on => set('octaveUp', on)} />)}
        <div className="voice-effect-card">
          {slider('bitDepth', 'Bit depth', 4, 16, 1, 'bits')}
          {slider('downsampleHz', 'Resample rate', 2000, 48000, 1000, 'Hz')}
        </div>
        {effectCard('echo', 'Echo', 0.3, off => <>{slider('echoMs', 'Echo delay', 30, 1000, 10, 'ms', off)}{slider('echoFeedback', 'Echo feedback', 0, 0.85, 0.01, '%', off)}</>)}
        {effectCard('reverb', 'Reverb', 0.4, off => slider('reverbSize', 'Reverb room size', 0, 1, 0.01, '%', off))}
      </div>
    )}

    {category === 'eq' && (
      <div className="stack">
        {([['preEqDb', 'bypassPreEq', 'pre'], ['postEqDb', 'bypassPostEq', 'post']] as const).map(([key, bypass, stage]) => (
          <div key={key} className="stack-sm">
            <div className="voice-eq-heading">
              <h3>{key === 'preEqDb' ? 'Before pitch and timbre' : 'After voice effects'}</h3>
              <div className="row">
                <OnOffButton label={`Bypass ${stage} EQ`} checked={fx[bypass]} disabled={disabled} onChange={on => set(bypass, on)} />
                <Button variant="ghost" disabled={disabled} onClick={() => set(key, Array(10).fill(0))}>
                  Reset {stage} EQ
                </Button>
              </div>
            </div>
            <div className="voice-equalizer">
              {['31', '62', '125', '250', '500', '1k', '2k', '4k', '8k', '16k'].map((band, index) => (
                <Field key={band} label={`${band} Hz`} valueText={`${fx[key][index]} dB`}>
                  <Slider min="-20" max="20" step="1" value={fx[key][index]} disabled={disabled || fx[bypass]}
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

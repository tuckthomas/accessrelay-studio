import { useEffect, useState } from 'react';

const storageKey = 'accessrelay.soundsMuted';
let sessionMuted: boolean | undefined;
function readMuted() {
  if (sessionMuted !== undefined) return sessionMuted;
  try { return localStorage.getItem(storageKey) === 'true'; }
  catch { return false; }
}

export function useAppSounds() {
  const [muted, setMuted] = useState(readMuted);
  useEffect(() => {
    const sync = (event: StorageEvent) => {
      if (event.key === storageKey || event.key === null) setMuted(readMuted());
    };
    window.addEventListener('storage', sync);
    return () => window.removeEventListener('storage', sync);
  }, []);
  return {
    muted,
    toggleSounds() {
      setMuted(!muted);
      try { localStorage.setItem(storageKey, String(!muted)); }
      catch { sessionMuted = !muted; }
    },
  };
}

// A short, damped impact with a lighter, higher return click.
function impact(context: AudioContext, release: boolean) {
  const buffer = context.createBuffer(1, Math.ceil(context.sampleRate * 0.04), context.sampleRate);
  const samples = buffer.getChannelData(0);
  const frequency = release ? 1050 : 630;
  for (let i = 0; i < samples.length; i++) {
    const t = i / context.sampleRate;
    const phase = 2 * Math.PI * frequency * t;
    const body = Math.sin(phase) + 0.45 * Math.sin(phase * 2.37);
    const noise = (Math.random() - 0.5) * Math.exp(-650 * t);
    samples[i] = (release ? 0.055 : 0.085) * (body * Math.exp(-210 * t) + noise);
  }
  return buffer;
}

let audio: AudioContext | undefined;
let clicks: AudioBuffer[] | undefined;
function play(release: boolean, delay = 0) {
  if (!window.AudioContext) return;
  try {
    audio ??= new AudioContext({ latencyHint: 'interactive' });
    if (audio.state === 'suspended') void audio.resume().catch(() => {});
    clicks ??= [impact(audio, false), impact(audio, true)];
    const source = audio.createBufferSource();
    source.buffer = clicks[release ? 1 : 0];
    source.connect(audio.destination);
    source.start(audio.currentTime + delay);
  } catch { /* Audio device unavailable. Keep controls usable. */ }
}

export function installButtonSounds(sound = play) {
  const pointers = new Set<number>();
  const keys = new Set<string>();
  const enabled = (target: EventTarget | null) => {
    const button = target instanceof Element && target.closest('button, [role="button"]');
    return button && !button.matches(':disabled, [aria-disabled="true"]') && !readMuted();
  };
  const controller = new AbortController();
  const { signal } = controller;
  const options = { capture: true, signal };
  window.addEventListener('pointerdown', event => {
    if (event.button !== 0 || !enabled(event.target)) return;
    pointers.add(event.pointerId);
    sound(false);
  }, options);
  window.addEventListener('pointerup', event => {
    if (pointers.delete(event.pointerId) && !readMuted()) sound(true);
  }, options);
  window.addEventListener('pointercancel', event => pointers.delete(event.pointerId), options);
  window.addEventListener('keydown', event => {
    if (event.repeat || !['Enter', ' '].includes(event.key) || !enabled(event.target)) return;
    keys.add(event.key);
    sound(false);
  }, options);
  window.addEventListener('keyup', event => {
    if (!keys.has(event.key)) return;
    if (!readMuted()) sound(true);
    // Space generates a click as the keyup default action.
    window.setTimeout(() => keys.delete(event.key), 0);
  }, options);
  window.addEventListener('click', event => {
    if (event.detail !== 0 || keys.size || !enabled(event.target)) return;
    sound(false);
    sound(true, 0.065);
  }, options);
  window.addEventListener('blur', () => { pointers.clear(); keys.clear(); }, { signal });
  return () => controller.abort();
}

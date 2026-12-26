import { useMemo, useRef, useState } from 'react';
import type { KeyboardEvent, PointerEvent } from 'react';
import { Button, Field, RangeHandle, Slider, StatusText } from '../../ui';

const seconds = (ms: number) => (ms / 1000).toFixed(3);

export function VoiceWaveform({ bins, durationMs, startMs, endMs, positionMs, disabled, onChange, minimumMs = 1000, label = 'Reference' }: {
  minimumMs?: number;
  label?: string;
  bins: { minimum: number; maximum: number }[];
  durationMs: number;
  startMs: number;
  endMs: number;
  positionMs: number;
  disabled: boolean;
  onChange: (range: { startMs: number; endMs: number }) => void;
}) {
  const surface = useRef<HTMLDivElement>(null);
  const selectionDrag = useRef<{ pointer: number; x: number; start: number; end: number; span: number } | null>(null);
  const [zoom, setZoom] = useState(false);
  const [viewOffset, setViewOffset] = useState<number | null>(null);
  const span = zoom ? Math.min(durationMs, Math.max(8000, (endMs - startMs) * 1.5 + 2000)) : durationMs;
  const viewStart = zoom ? Math.max(0, Math.min(durationMs - span, viewOffset ?? (startMs + endMs - span) / 2)) : 0;
  const left = (value: number) => Math.max(0, Math.min(100, (value - viewStart) / Math.max(1, span) * 100));

  const bars = useMemo(() => {
    const start = Math.floor(viewStart / Math.max(1, durationMs) * bins.length);
    const finish = Math.min(bins.length, Math.ceil((viewStart + span) / Math.max(1, durationMs) * bins.length));
    const count = Math.min(800, Math.max(1, finish - start));
    return Array.from({ length: count }, (_, index) => {
      let minimum = 0, maximum = 0;
      const first = start + Math.floor(index / count * (finish - start));
      const last = Math.max(first + 1, start + Math.ceil((index + 1) / count * (finish - start)));
      for (let cursor = first; cursor < last && cursor < bins.length; cursor++) {
        minimum = Math.min(minimum, bins[cursor]?.minimum || 0);
        maximum = Math.max(maximum, bins[cursor]?.maximum || 0);
      }
      return { x: index / count * 1000, top: 70 - maximum * 58, bottom: 70 - minimum * 58 };
    });
  }, [bins, durationMs, viewStart, span]);

  function move(which: 'start' | 'end', value: number) {
    value = Math.round(Math.max(0, Math.min(durationMs, value)));
    onChange(which === 'start' ? { startMs: Math.min(value, endMs - minimumMs), endMs } : { startMs, endMs: Math.max(startMs + minimumMs, value) });
  }
  function key(event: KeyboardEvent<HTMLButtonElement>, which: 'start' | 'end') {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
    event.preventDefault();
    const value = which === 'start' ? startMs : endMs;
    move(which, event.key === 'Home' ? 0 : event.key === 'End' ? durationMs : value + (event.key === 'ArrowRight' ? 1 : -1) * (event.shiftKey ? 1000 : 100));
  }
  function drag(event: PointerEvent<HTMLButtonElement>, which: 'start' | 'end') {
    if (!event.currentTarget.hasPointerCapture(event.pointerId) || disabled) return;
    const rect = surface.current?.getBoundingClientRect();
    if (!rect) return;
    move(which, viewStart + (event.clientX - rect.left) / rect.width * span);
  }

  return <div>
    <div className="voice-wave-toolbar">
      <StatusText>Drag an edge to trim, or drag the selection to move it.</StatusText>
      <Button variant="ghost" onClick={() => { setZoom(!zoom); setViewOffset(null); }} disabled={disabled}>
        {zoom ? 'Show full clip' : 'Zoom to selection'}
      </Button>
    </div>
    <div className="voice-wave-surface" ref={surface}>
      <svg viewBox="0 0 1000 140" preserveAspectRatio="none" role="img" aria-label={label + ' audio waveform'}>
        <line x1="0" x2="1000" y1="70" y2="70" stroke="var(--line)" />
        {bars.map((bar, index) => <line key={index} x1={bar.x} x2={bar.x} y1={bar.top} y2={Math.max(bar.top + 1, bar.bottom)} stroke="var(--accent)" strokeWidth="1.5" />)}
      </svg>
      <div className="voice-wave-shade" style={{ left: 0, width: left(startMs) + '%' }} />
      <div className="voice-wave-shade" style={{ left: left(endMs) + '%', right: 0 }} />
      <div
        className={'voice-wave-selection' + (disabled ? ' is-disabled' : '')}
        style={{ left: left(startMs) + '%', width: Math.max(0, left(endMs) - left(startMs)) + '%' }}
        onPointerDown={event => {
          if (disabled) return;
          event.currentTarget.setPointerCapture(event.pointerId);
          selectionDrag.current = { pointer: event.pointerId, x: event.clientX, start: startMs, end: endMs, span };
          event.preventDefault();
        }}
        onPointerMove={event => {
          const dragState = selectionDrag.current;
          const bounds = surface.current?.getBoundingClientRect();
          if (!dragState || dragState.pointer !== event.pointerId || !bounds || disabled) return;
          const delta = Math.round((event.clientX - dragState.x) / bounds.width * dragState.span);
          const start = Math.max(0, Math.min(durationMs - (dragState.end - dragState.start), dragState.start + delta));
          onChange({ startMs: start, endMs: start + dragState.end - dragState.start });
        }}
        onPointerUp={event => {
          selectionDrag.current = null;
          if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
        }}
        onPointerCancel={() => { selectionDrag.current = null; }}
      />
      {(['start', 'end'] as const).map(which => (
        <RangeHandle
          key={which}
          className={'voice-wave-handle voice-wave-' + which}
          label={label + ' selection ' + which}
          min={0}
          max={durationMs / 1000}
          value={(which === 'start' ? startMs : endMs) / 1000}
          valueText={seconds(which === 'start' ? startMs : endMs) + ' seconds'}
          positionPercent={left(which === 'start' ? startMs : endMs)}
          disabled={disabled}
          onKeyDown={event => key(event, which)}
          onPointerDown={event => { if (!disabled) { event.currentTarget.setPointerCapture(event.pointerId); event.preventDefault(); } }}
          onPointerMove={event => drag(event, which)}
          onPointerUp={event => { if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId); }}
        >
          <span>{which === 'start' ? 'Start' : 'End'}</span>
        </RangeHandle>
      ))}
      {positionMs >= viewStart && positionMs <= viewStart + span && (
        <div className="voice-wave-playhead" style={{ left: left(positionMs) + '%' }} />
      )}
    </div>
    <div className="voice-wave-ruler"><span>{seconds(viewStart)} s</span><span>{seconds(viewStart + span)} s</span></div>
    {zoom && durationMs > span && (
      <Field label="Move waveform view">
        <Slider min={0} max={durationMs - span} step={100} value={viewStart} disabled={disabled}
          onChange={event => setViewOffset(Number(event.target.value))} />
      </Field>
    )}
  </div>;
}

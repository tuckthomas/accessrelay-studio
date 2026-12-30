import { useEffect, useRef, useState } from 'react';
import { Badge, Button, Card, DirtyFormFooter, Disclosure, Field, Icon, KeyValueList, Meter, MetricGrid, MetricTile, Slider, StatusText, Toggle, formatMs, type PageProps } from '../../ui';
import { useDraftSettings } from '../../hooks/useDraftSettings';

const lower = (value: string) => value ? value[0].toLowerCase() + value.slice(1) : '';
const probes = ['P1, the upper right paddle', 'P2, the lower right paddle', 'P3, the upper left paddle', 'P4, the lower left paddle'];
const expected = ['smallRight', 'largeRight', 'smallLeft', 'largeLeft'];

const reach = 43;
const point = (x = 0, y = 0) => ({ left: (50 + x / 32768 * reach) + '%', top: (50 - y / 32768 * reach) + '%' });
const hex = (buttons: unknown) => '0x' + Number(buttons || 0).toString(16).toUpperCase().padStart(4, '0');
const position = (input: any, side: string) => 'X ' + Number(input?.[side + 'X'] || 0) + ' · Y ' + Number(input?.[side + 'Y'] || 0);

export function InputResponse({ state, status, command, perform, busyAction }: PageProps & {
  perform: (action: string, args?: any) => void; busyAction: string;
}) {
  const savedDeadzone = state.deadzone || { leftPercent: 0, rightPercent: 0 };
  const { draft: deadzone, setDraft: setDeadzone, dirty, reset, markSaved } = useDraftSettings(savedDeadzone);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');
  const [probe, setProbe] = useState(false);
  const [probeStep, setProbeStep] = useState(0);
  const [probeDone, setProbeDone] = useState(false);
  const probePulse = useRef(0);

  useEffect(() => {
    if (!probe || status.paddlePulse === probePulse.current) return;
    probePulse.current = status.paddlePulse;
    if (lower(String(status.lastPaddles || '')) === expected[probeStep]) {
      if (probeStep === 3) { setProbe(false); setProbeDone(true); }
      else setProbeStep(probeStep + 1);
    }
  }, [status.paddlePulse, status.lastPaddles, probe, probeStep]);

  const input = status.input || {};
  const output = status.outputActive ? status.output || {} : null;

  return <div className="page-stack">
    <Card title="Sticks & triggers" description="Move each stick to see what Studio reads. Movement inside the ring is ignored, which stops stick drift.">
      <div className="stick-grid">
        {(['left', 'right'] as const).map(side => {
          const key = side === 'left' ? 'leftPercent' as const : 'rightPercent' as const;
          const name = side === 'left' ? 'Left' : 'Right';
          const x = Number(input[side + 'X'] || 0), y = Number(input[side + 'Y'] || 0);
          const distance = Math.min(100, Math.round(Math.hypot(x, y) / 32767 * 100));
          return <div key={side} className="stick-panel">
            <div className="stick-pad" aria-hidden="true">
              <span className="stick-deadzone" style={{ width: deadzone[key] / 100 * reach * 2 + '%', height: deadzone[key] / 100 * reach * 2 + '%' }} />
              <span className="stick-point stick-physical" style={point(x, y)} />
              {output && <span className="stick-point" style={point(output[side + 'X'], output[side + 'Y'])} />}
            </div>
            <div className="stick-settings">
              <Field label={name + ' stick deadzone'} valueText={deadzone[key] + '%'} hint={'The stick is ' + distance + '% from the center now.'}>
                <Slider min={0} max={50} step={0.5} value={deadzone[key]} disabled={!!status.training}
                  onChange={event => { setDeadzone({ ...deadzone, [key]: Number(event.target.value) }); setMessage(''); }} />
              </Field>
              <Meter label={name + ' trigger'} value={input[side + 'Trigger'] || 0} max={255} />
            </div>
          </div>;
        })}
      </div>
      <div className="stick-legend">
        <span><i className="stick-key stick-key-physical" aria-hidden="true" />Your controller</span>
        <span><i className="stick-key" aria-hidden="true" />{output ? 'What the game gets' : 'What the game gets, once the controller is started'}</span>
      </div>
      <DirtyFormFooter
        dirty={dirty}
        busy={busy}
        disabled={!!status.training}
        saveLabel="Save deadzones"
        discardLabel="Discard edits"
        error={error}
        message={message}
        onDiscard={() => { reset(); setError(''); setMessage(''); }}
        onSave={async () => {
          setBusy(true); setError(''); setMessage('');
          try {
            await command('deadzoneSave', deadzone);
            markSaved(deadzone);
            setMessage('Stick deadzones saved.');
          } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
          finally { setBusy(false); }
        }}
      />
    </Card>

    <div className="split-grid">
      <Card title="Connection" description="What Studio does with this controller.">
        <div className="stack">
          <Toggle label="Start automatically when connected" checked={!!state.autoConnect} disabled={busyAction === 'autoConnectSet'}
            onChange={enabled => perform('autoConnectSet', { enabled })} />
          <Toggle label="Hide it from other apps while started"
            description={state.canHideController ? 'Stops games from seeing two controllers.' : 'Requires the HidHide driver.'}
            checked={!!state.hideController} disabled={busyAction === 'hideControllerSet' || (!state.canHideController && !state.hideController)}
            onChange={enabled => perform('hideControllerSet', { enabled })} />
        </div>
      </Card>

      <Card title="Paddle check" description="Check that Studio sees each paddle or back button.">
        {probe ? (
          <div className="stack">
            <div>
              <Badge tone="mint">{probeStep + 1} of 4</Badge>
              <h3>Press {probes[probeStep]}</h3>
            </div>
            <div className="card-footer-bar">
              <span className="saved-note">Press each paddle when prompted</span>
              <Button onClick={() => setProbe(false)}>Cancel check</Button>
            </div>
          </div>
        ) : (
          <div className="stack">
            {probeDone ? <StatusText tone="success" live>All four paddles work.</StatusText>
              : <p className="subtle">On an Elite controller, use the default profile with no profile lights on.</p>}
            <div className="card-footer-bar">
              <span className="saved-note">
                {status.outputActive ? 'Stop controller output first' : !status.supportsEliteKeypad ? 'This controller does not report paddles' : 'Ready to check'}
              </span>
              <Button disabled={!status.supportsEliteKeypad || status.outputActive} onClick={() => {
                setProbeStep(0); probePulse.current = status.paddlePulse; setProbe(true); setProbeDone(false);
              }}>
                <Icon name="gamepad" size={17} />Check paddles
              </Button>
            </div>
          </div>
        )}
      </Card>
    </div>

    <Disclosure title="Polling & raw diagnostics">
      <div className="stack">
        <MetricGrid columns={3}>
          <MetricTile label="Typical input poll" value={formatMs(status.meanPollMs)} />
          <MetricTile label="p95 input poll" value={formatMs(status.p95PollMs)} />
          <MetricTile label="p99 input poll" value={formatMs(status.p99PollMs)} />
        </MetricGrid>
        <KeyValueList items={[
          { label: 'Physical buttons bitmask', value: hex(input.buttons), mono: true },
          { label: 'Virtual buttons bitmask', value: hex(status.output?.buttons), mono: true },
          { label: 'Physical left stick', value: position(input, 'left'), mono: true },
          { label: 'Physical right stick', value: position(input, 'right'), mono: true },
          { label: 'Virtual left stick', value: position(status.output, 'left'), mono: true },
          { label: 'Virtual right stick', value: position(status.output, 'right'), mono: true },
        ]} />
      </div>
    </Disclosure>
  </div>;
}

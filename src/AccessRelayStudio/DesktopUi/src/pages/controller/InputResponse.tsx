import { useEffect, useRef, useState } from 'react';
import { Badge, Button, Card, DirtyFormFooter, Disclosure, Field, Icon, Input, KeyValueList, Meter, MetricGrid, MetricTile, formatMs, type PageProps } from '../../ui';
import { useDraftSettings } from '../../hooks/useDraftSettings';

const lower = (value: string) => value ? value[0].toLowerCase() + value.slice(1) : '';
const probes = ['Small left paddle', 'Large left paddle', 'Small right paddle', 'Large right paddle'];
const expected = ['smallLeft', 'largeLeft', 'smallRight', 'largeRight'];

export function InputResponse({ state, status, command }: PageProps) {
  const savedDeadzone = state.deadzone || { leftPercent: 0, rightPercent: 0 };
  const { draft: deadzone, setDraft: setDeadzone, dirty, reset, markSaved } = useDraftSettings(savedDeadzone);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');
  const [probe, setProbe] = useState(false);
  const [probeStep, setProbeStep] = useState(0);
  const probePulse = useRef(0);

  useEffect(() => {
    if (!probe || status.paddlePulse === probePulse.current) return;
    probePulse.current = status.paddlePulse;
    if (lower(String(status.lastPaddles || '')) === expected[probeStep]) {
      if (probeStep === 3) { setProbe(false); setMessage('All four paddle inputs were seen.'); }
      else setProbeStep(probeStep + 1);
    }
  }, [status.paddlePulse, status.lastPaddles, probe, probeStep]);

  const inputHex = '0x' + Number(status.input?.buttons || 0).toString(16).toUpperCase().padStart(4, '0');
  const outputHex = '0x' + Number(status.output?.buttons || 0).toString(16).toUpperCase().padStart(4, '0');

  return <div className="page-stack">
    <div className="device-readout">
      <Card title="Physical input" description={status.connected ? status.deviceName : 'No physical controller connected.'}>
        <StateReadout state={status.input || {}} />
      </Card>
      <Card title="Virtual output" description={status.outputStatus || 'Controller output is off.'}>
        <StateReadout state={status.output || {}} />
      </Card>
    </div>

    <div className="split-grid">
      <Card title="Stick deadzone" description="Keep small stick drift from reaching the virtual controller.">
        <div className="stack">
          <div className="form-grid">
            {(['leftPercent', 'rightPercent'] as const).map(key => (
              <Field key={key} label={key === 'leftPercent' ? 'Left stick deadzone' : 'Right stick deadzone'} hint="Set to 0% to leave the stick unfiltered.">
                <div className="field-unit">
                  <Input
                    type="number"
                    min={0}
                    max={50}
                    step={0.5}
                    value={deadzone[key]}
                    onChange={event => { setDeadzone({ ...deadzone, [key]: Number(event.target.value) }); setMessage(''); }}
                  />
                  <span>%</span>
                </div>
              </Field>
            ))}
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
        </div>
      </Card>

      <Card title="Elite paddle check" description="Check that Studio sees each paddle on an Elite controller.">
        {probe ? (
          <div className="stack">
            <div>
              <Badge tone="mint">{probeStep + 1} of 4</Badge>
              <h3>Press the {probes[probeStep].toLowerCase()}</h3>
            </div>
            <div className="card-footer-bar">
              <span className="saved-note">Press each paddle when prompted</span>
              <Button onClick={() => setProbe(false)}>Cancel check</Button>
            </div>
          </div>
        ) : (
          <div className="stack">
            <p className="subtle">Use the controller's default profile, with no profile lights on. If the paddles aren't seen, use a USB cable and a profile that maps them to the number pad.</p>
            <div className="card-footer-bar">
              <span className="saved-note">
                {status.outputActive ? 'Stop controller output first' : !status.supportsEliteKeypad ? 'Requires Elite controller paddles' : 'Ready to check'}
              </span>
              <Button disabled={!status.supportsEliteKeypad || status.outputActive} onClick={() => {
                setProbeStep(0); probePulse.current = status.paddlePulse; setProbe(true); setMessage(''); setError('');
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
          { label: 'Physical buttons bitmask', value: inputHex, mono: true },
          { label: 'Virtual buttons bitmask', value: outputHex, mono: true },
        ]} />
      </div>
    </Disclosure>
  </div>;
}

function StateReadout({ state }: { state: any }) {
  return <div className="page-stack">
    <div className="input-pair">
      {(['left', 'right'] as const).map(side => {
        const x = Number(state[side + 'X'] || 0);
        const y = Number(state[side + 'Y'] || 0);
        return <div key={side}>
          <p className="subtle stick-label">{side === 'left' ? 'Left stick' : 'Right stick'}</p>
          <div className="stick-pad">
            <span className="stick-point" style={{ left: (50 + x / 32768 * 43) + '%', top: (50 - y / 32768 * 43) + '%' }} />
          </div>
          <p className="input-values">X {x} · Y {y}</p>
        </div>;
      })}
    </div>
    <div className="form-grid">
      <Meter label="Left trigger" value={state.leftTrigger || 0} max={255} />
      <Meter label="Right trigger" value={state.rightTrigger || 0} max={255} />
    </div>
  </div>;
}

import { useEffect, useRef, useState } from 'react';
import { desktop } from '../api';
import { Button, Card, Disclosure, KeyValueList, Modal, Notice, StatusText, Toggle, type PageProps } from '../ui';

interface ReportState {
  enabled: boolean;
  performance: boolean;
  failure: boolean;
  storageFailed?: boolean;
  simulated?: boolean;
  verification?: boolean;
}
interface Preview { id: string; json: string; recipient: string | null }

const playbackReasons: Record<string, string> = {
  mediaStalled: 'Audio and video stopped arriving',
  media: 'Media playback ended',
  channelAssociation: 'The Xbox data channel lost its connection',
  channelSend: 'The Xbox data channel could not send data',
  channelTransport: 'The Xbox data channel failed',
  connectionLost: 'The connection to the console was lost',
  sessionCheck: 'Studio could not confirm the Xbox session',
  playback: 'Playback ended unexpectedly',
};

function ReportContents({ json }: { json: string }) {
  const data = JSON.parse(json);
  const usage = data.resources;
  const items = [
    { label: 'First interface frame', value: data.firstFrameMs == null ? 'Unavailable' : (data.firstFrameMs / 1000).toFixed(2) + ' s' },
    ...(usage ? [
      { label: usage.scope === 'studioAndWebView' ? 'Studio and WebView2 CPU' : 'Studio CPU', value: usage.cpuPercent == null ? 'Unavailable' : usage.cpuPercent + '%' },
      ...(usage.intervalMs > 0 ? [{ label: 'CPU sample length', value: (usage.intervalMs / 1000).toFixed(2) + ' s' }] : []),
      { label: 'Private committed memory', value: `${usage.privateCommitMiB} MiB` },
    ] : []),
    { label: 'Interface failures', value: `${data.interfaceFailures ?? 0}${data.lastFailure ? ' · ' + data.lastFailure : ''}` },
    ...(data.playback ? [
      { label: 'Remote Play interruptions', value: data.playback.interruptions },
      { label: 'Last interruption', value: playbackReasons[data.playback.lastInterruption] ?? playbackReasons.playback },
    ] : []),
  ];
  return <div className="stack">
    <KeyValueList items={items} />
    {data.firstFrameMs != null && <p className="subtle">This timer starts inside Studio and stops when Dashboard first renders. Windows launch time and the wait for controls to respond can differ.</p>}
    <Disclosure title="View exact report (JSON)">
      <pre className="diagnostic-preview" tabIndex={0} aria-label="Report contents">{json}</pre>
    </Disclosure>
  </div>;
}

export function DiagnosticsPanel({ command }: Pick<PageProps, 'command'>) {
  const [state, setState] = useState<ReportState>();
  const [report, setReport] = useState<Preview>();
  const [consent, setConsent] = useState(false);
  const [busy, setBusy] = useState('');
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');
  const openerRef = useRef<HTMLButtonElement | null>(null);

  useEffect(() => {
    let current = true;
    const load = () => {
      void command('diagnostics.state').then(value => { if (current) setState(value); })
        .catch(() => { if (current) setError('Could not read diagnostic preferences.'); });
    };
    load();
    const unsubscribe = desktop.subscribe(event => { if (event.type === 'diagnosticsChanged') load(); });
    return () => { current = false; unsubscribe(); };
  }, [command]);

  async function run(action: string, args: object) {
    if (busy) return;
    setBusy(action); setError(''); setMessage('');
    try {
      const value = await command('diagnostics.' + action, args);
      if (action === 'retention') {
        setState(value);
        setMessage(value.enabled ? 'Local reports enabled. You decide what to share.' : 'Local reports turned off and saved copies cleared.');
      } else if (action === 'preview') {
        setConsent(false);
        setReport(value);
      } else {
        setMessage(value);
        if (action === 'email') { setReport(undefined); setConsent(false); }
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not complete the report action.');
    } finally { setBusy(''); }
  }

  function dismiss() {
    if (busy || !report) return;
    void command('diagnostics.dismiss', { id: report.id }).catch(() => {});
    setReport(undefined); setConsent(false); setMessage(''); setError('');
    requestAnimationFrame(() => openerRef.current?.focus({ preventScroll: true }));
  }

  const status = error ? <Notice tone="danger">{error}</Notice> : message ? <Notice tone="success">{message}</Notice> : null;
  return <Card title="Diagnostic reports" description="Help troubleshoot Remote Play, interface failures, and performance. Nothing is sent automatically.">
    <div className="stack">
      <p className="subtle">Reports include software versions, startup time, a resource sample, and failure counts. They exclude account details, console names, addresses, file paths, logs, controller input, audio, and video.</p>
      {state && (
        <Toggle
          label="Keep recent reports on this PC"
          checked={state.enabled}
          disabled={!!busy}
          description="Keep the latest performance sample and most recent failure. Turning this off deletes both reports and any saved stream and vision measurements."
          onChange={enabled => void run('retention', { enabled })}
        />
      )}
      {state?.storageFailed && <Notice tone="warning">Studio could not save the latest report on this PC.</Notice>}
      {state?.enabled && !state.storageFailed && !state.performance && <p className="subtle">A performance sample takes about 30 seconds. You can keep using Studio.</p>}
      <div className="row">
        <Button variant="primary" disabled={!!busy} onClick={event => { openerRef.current = event.currentTarget; void run('preview', { kind: 'manual' }); }}>Review current report</Button>
        {state?.performance && <Button disabled={!!busy} onClick={event => { openerRef.current = event.currentTarget; void run('preview', { kind: 'performance' }); }}>Review saved performance</Button>}
        {state?.failure && <Button disabled={!!busy} onClick={event => { openerRef.current = event.currentTarget; void run('preview', { kind: 'failure' }); }}>Review last failure</Button>}
      </div>
      {busy === 'preview' && <StatusText live>Preparing report…</StatusText>}
      {!report && status}
    </div>
    <Modal
      open={!!report}
      onClose={dismiss}
      title="Review diagnostic report"
      description="Check the exact contents below. Save a copy or choose to share this report by email."
      footer={report && <>
        <Button disabled={!!busy} onClick={dismiss}>Cancel</Button>
        <Button disabled={!!busy || state?.simulated} busy={busy === 'save'} onClick={() => void run('save', { id: report.id })}>Save JSON</Button>
        {report.recipient && (
          <Button variant="primary" disabled={!consent || !!busy || state?.simulated} busy={busy === 'email'}
            onClick={() => void run('email', { id: report.id, consent })}>
            Open email draft
          </Button>
        )}
      </>}
    >
      {report && <>
        <ReportContents json={report.json} />
        {report.recipient ? (
          <Toggle
            label="Include this report in an email"
            checked={consent}
            disabled={!!busy}
            onChange={setConsent}
            description={<>To <strong className="diagnostic-contact">{report.recipient}</strong>. Your mail app opens a draft. If you press Send there, the recipient will see your email address.</>}
          />
        ) : (
          <StatusText>{state?.verification ? 'Email is disabled in the isolated test profile.' : 'This build has no support address configured. Save a copy to share yourself.'}</StatusText>
        )}
        {state?.simulated && <StatusText>This is a sample report. Saving and email are available in the desktop app.</StatusText>}
        {status}
      </>}
    </Modal>
  </Card>;
}

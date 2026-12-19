import { useState } from 'react';
import { Button, Card, KeyValueList, Notice, StatusText } from '../ui';
import { useAssistantState } from '../hooks/useAssistantState';

const errorLabels: Record<string, string> = {
  workerRejectedInputs: 'Check reviewed inputs and installed offline dependencies.',
  offlineWorkerFailed: 'Inspect the local job logs.',
  jobResourceLimit: 'The resource budget was reached.',
  cancelledOrExpired: 'Cancelled or access expired.',
  reportBounds: 'The bounded report could not be read.',
};

export function TrainingJobsPanel({ initial, command }: { initial: any; command: (action: string, args?: any) => Promise<any> }) {
  const [panel, setPanel] = useAssistantState(initial, command);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');

  const run = async (action: string, args: any) => {
    setBusy(action); setError('');
    try { setPanel(await command(action, args)); }
    catch (failure) { setError(failure instanceof Error ? failure.message : String(failure)); }
    finally { setBusy(''); }
  };

  return <Card className="training-jobs" title="Offline training jobs">
    <div className="stack">
      {error && <Notice tone="danger">{error}</Notice>}
      <p className="subtle">Choose reviewed train/validation sessions, a threshold file, a trusted Python executable, and an output workspace. Registrations last until Studio closes.</p>
      <div className="row">
        {([
          ['dataset', 'Register dataset folder'],
          ['thresholds', 'Register thresholds'],
          ['python', 'Choose Python interpreter'],
          ['workspace', 'Choose output workspace'],
        ] as const).map(([kind, label]) => (
          <Button key={kind} busy={busy === 'assistantRegister'} onClick={() => void run('assistantRegister', { kind })}>{label}</Button>
        ))}
      </div>
      <KeyValueList items={[
        { label: 'Interpreter', value: panel?.registration?.interpreterRegistered ? 'Registered' : 'Not chosen' },
        { label: 'Workspace', value: panel?.registration?.workspaceRegistered ? 'Registered' : 'Not chosen' },
        ...(panel?.registration?.workspacePath ? [{ label: 'Local output folder', value: panel.registration.workspacePath, mono: true }] : []),
        ...(panel?.registration?.inputs ?? []).map((item: any) => ({
          label: item.label + (item.path ? ' · ' + item.path : ''),
          value: item.id,
          mono: true,
        })),
      ]} />
      {panel?.jobs?.map((job: any) => (
        <div className="stack-sm" key={job.id}>
          <div className="detail-line">
            <StatusText>{job.kind} · {job.state}{job.errorCode ? ' · ' + (errorLabels[job.errorCode] || 'Inspect the local job logs.') : ''}</StatusText>
            {['queued', 'running'].includes(job.state) && (
              <Button onClick={() => void run('assistantCancelJob', { id: job.id })}>Cancel job</Button>
            )}
          </div>
          {job.report && <pre className="subtle">{JSON.stringify(job.report, null, 2)}</pre>}
        </div>
      ))}
      <p className="subtle">Jobs use bounded CPU, time, and storage budgets. Starting another foreground action cancels the offline job.</p>
    </div>
  </Card>;
}

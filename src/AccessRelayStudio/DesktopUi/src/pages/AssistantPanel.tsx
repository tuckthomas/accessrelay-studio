import { useState } from 'react';
import { Button, Card, Disclosure, Field, Modal, Notice, Select, SelectOption, StatusText, Textarea, Toggle } from '../ui';
import { isDesignPreview } from '../api';
import { useAssistantState } from '../hooks/useAssistantState';

export function AssistantPanel({ initial, command }: { initial: any; command: (action: string, args?: any) => Promise<any> }) {
  const [panel, setPanel] = useAssistantState(initial, command);
  const [drafts, setDrafts] = useState(false);
  const [offline, setOffline] = useState(false);
  const [minutes, setMinutes] = useState(15);
  const [review, setReview] = useState<any>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');

  const run = async (action: string, args: any = {}) => {
    setBusy(action); setError(''); setMessage('');
    try {
      const value = await command(action, args);
      if (action === 'assistantReview') setReview(value);
      else {
        if (value?.access) setPanel(value);
        if (action === 'assistantApply') { setReview(null); setMessage('Draft applied. Output and scripts remain off. Undo is available until this profile changes.'); }
        else if (action === 'assistantUndo') setMessage('The previous profile was restored with processing off.');
      }
    } catch (failure) { setError(failure instanceof Error ? failure.message : 'The assistant action could not finish.'); }
    finally { setBusy(''); }
  };

  const access = panel?.access;
  return <Card className="assistant-panel" title="Assistant access" description="Let an MCP assistant inspect Studio, suggest reversible changes, and help review local training work.">
    <div className="stack">
      {isDesignPreview && <StatusText tone="warning">Design preview: assistant controls are sample data. No MCP bridge is running.</StatusText>}
      {!panel?.bridgeAvailable && <Notice tone="warning">Open the complete published app to include the assistant bridge and rehearsal worker.</Notice>}
      <p className="subtle">Access starts off each time Studio opens. This connection exposes no raw audio or screenshots and cannot start controllers, capture, speech, or models.</p>
      <Toggle label="Allow configuration drafts" description="You review and apply drafts here; the assistant cannot apply them." checked={drafts} onChange={setDrafts} />
      <Toggle label="Allow offline training workflows" description="Use only datasets and tools you register in Model Training." checked={offline} onChange={setOffline} />
      <div className="form-grid">
        <Field label="Access duration">
          <Select value={minutes} onValueChange={selectionValue => setMinutes(Number(selectionValue))}>
            {[15, 30, 60].map(value => <SelectOption key={value} value={value}>{value} minutes</SelectOption>)}
          </Select>
        </Field>
      </div>
      <div className="row">
        <Button active={!!access?.enabled} aria-pressed={undefined} disabled={!panel?.bridgeAvailable} busy={busy === 'assistantConfigure'}
          onClick={() => void run('assistantConfigure', { enabled: true, drafts, offline, minutes })}>
          {access?.enabled ? 'Renew assistant access' : 'Enable assistant access'}
        </Button>
        <Button variant={access?.enabled ? 'danger' : 'secondary'} disabled={!access?.enabled}
          onClick={() => void run('assistantConfigure', { enabled: false, minutes: 15 })}>
          Revoke assistant access
        </Button>
      </div>
      {access?.enabled && (
        <StatusText tone="success">
          Expires {access.expiresAtUtc ? new Date(access.expiresAtUtc).toLocaleTimeString() : 'soon'}. Drafts: {access.drafts ? 'on' : 'off'}. Offline workflows: {access.offline ? 'on' : 'off'}.
        </StatusText>
      )}
      <p className="subtle">Renewing access or changing permissions cancels pending drafts and jobs. Stop All also revokes access.</p>
      <Disclosure title="Connect your assistant client">
        <p className="subtle">Open Studio, enable access, then add this stdio configuration to your MCP-compatible client.</p>
        <Textarea aria-label="MCP client configuration" readOnly rows={8} value={panel?.clientConfiguration || 'Available in the installed app.'} spellCheck={false} />
      </Disclosure>
      <div className="stack-sm">
        <h3>Proposed changes</h3>
        {!panel?.drafts?.length && <p className="subtle">No pending drafts.</p>}
        {panel?.drafts?.map((draft: any) => (
          <div className="detail-line" key={draft.id}>
            <span>{draft.profileName} · {draft.changes.join(' ')}</span>
            <div className="row">
              <Button onClick={() => void run('assistantReview', { id: draft.id })}>Review draft</Button>
              <Button onClick={() => void run('assistantDiscard', { id: draft.id })}>Discard draft</Button>
            </div>
          </div>
        ))}
        <div className="row">
          <Button disabled={!panel?.canUndo} busy={busy === 'assistantUndo'} onClick={() => void run('assistantUndo')}>Undo last assistant change</Button>
        </div>
      </div>
      {message && <Notice tone="success">{message}</Notice>}
      {error && <Notice tone="danger">{error}</Notice>}
    </div>
    <Modal open={!!review} onClose={() => setReview(null)} title="Review assistant draft"
      description="Review the exact change. Stop processing and save or discard other edits before applying."
      footer={<>
        <Button onClick={() => setReview(null)}>Keep reviewing later</Button>
        <Button variant="primary" busy={busy === 'assistantApply'} onClick={() => void run('assistantApply', { id: review.view.id })}>Apply with processing off</Button>
      </>}
      wide
    >
      {review && (
        <div className="stack">
          <Notice>{review.warning} Controller navigation can stay on; release its switch after applying.</Notice>
          <ul>{review.view.changes.map((change: string) => <li key={change}>{change}</li>)}</ul>
          {review.view.simulation && (
            <p className="subtle">Production-engine rehearsal: {review.view.simulation.valid ? 'passed specified synthetic events' : 'failed'}.</p>
          )}
          <Disclosure title="Exact original and proposed setup">
            <h3>Original</h3>
            <pre>{JSON.stringify(review.original, null, 2)}</pre>
            <h3>Proposed</h3>
            <pre>{JSON.stringify(review.proposed, null, 2)}</pre>
          </Disclosure>
        </div>
      )}
    </Modal>
  </Card>;
}

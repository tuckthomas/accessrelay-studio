import { useEffect, useState } from 'react';
import {
  Badge, Button, Card, ConfirmDialog, Field, Icon, Input, Notice, Select, SelectOption, StatusText,
} from '../../ui';

type ProviderKind = 'localGguf' | 'openAiCompatible' | 'openAi' | 'anthropic' | 'gemini' | 'plugin';
type ProviderStatus = {
  id: string;
  name: string;
  kind: ProviderKind;
  baseUrl: string;
  model: string;
  localModelId: string;
  contextLength: number;
  gpuLayers: number;
  idleUnloadMinutes: number;
  hasApiKey: boolean;
  apiKeyHint: string;
  isActive: boolean;
  available: boolean;
  statusMessage?: string | null;
};
type LocalModelInfo = {
  id: string;
  name: string;
  bytes: number;
  fitLevel: string;
  fitReason: string;
  active: boolean;
};
type LlmState = {
  activeProviderId: string;
  providers: ProviderStatus[];
  localModels: LocalModelInfo[];
  engineInstalled: boolean;
  loadedLocalModelId?: string | null;
  loadedLocalModelName?: string | null;
  serverState?: string | null;
  lastError?: string | null;
};

const kindLabels: Record<ProviderKind, string> = {
  localGguf: 'Local GGUF model (llama.cpp)',
  openAiCompatible: 'Custom OpenAI-compatible endpoint',
  openAi: 'OpenAI',
  anthropic: 'Anthropic',
  gemini: 'Google Gemini',
  plugin: 'Marketplace add-on provider',
};

const defaultUrls: Record<ProviderKind, string> = {
  localGguf: '',
  openAiCompatible: 'http://127.0.0.1:11434/v1',
  openAi: 'https://api.openai.com/v1',
  anthropic: 'https://api.anthropic.com',
  gemini: 'https://generativelanguage.googleapis.com',
  plugin: '',
};

const formatSize = (bytes: number) => bytes >= 2 ** 30 ? (bytes / 2 ** 30).toFixed(1).replace('.0', '') + ' GB' : Math.round(bytes / 2 ** 20) + ' MB';

export function AiProvidersSettings({
  command,
  openLanguageModels,
}: {
  command: (action: string, args?: any) => Promise<any>;
  openLanguageModels?: () => void;
}) {
  const [state, setState] = useState<LlmState | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [testResults, setTestResults] = useState<Record<string, { ok: boolean; message: string; latencyMs: number; models?: string[] }>>({});
  const [removingId, setRemovingId] = useState<string | null>(null);

  // Add / edit draft
  const [editingId, setEditingId] = useState<string | null>(null);
  const [draftId, setDraftId] = useState('');
  const [draftName, setDraftName] = useState('');
  const [draftKind, setDraftKind] = useState<ProviderKind>('openAiCompatible');
  const [draftBaseUrl, setDraftBaseUrl] = useState('http://127.0.0.1:11434/v1');
  const [draftModel, setDraftModel] = useState('');
  const [draftLocalModelId, setDraftLocalModelId] = useState('');
  const [draftContext, setDraftContext] = useState('8192');
  const [draftGpuLayers, setDraftGpuLayers] = useState('-1');
  const [draftIdleMinutes, setDraftIdleMinutes] = useState('10');
  const [draftApiKey, setDraftApiKey] = useState('');
  const [fetchedModels, setFetchedModels] = useState<string[]>([]);

  const load = async () => {
    setError('');
    try {
      const next = await command('load');
      if (next?.providers) setState(next);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    }
  };

  useEffect(() => { void load(); }, []);

  function startNew(kind: ProviderKind = 'openAiCompatible') {
    setEditingId('__new__');
    setDraftId(kind === 'openAi' ? 'openai' : kind === 'anthropic' ? 'anthropic' : kind === 'gemini' ? 'gemini' : 'custom-' + Math.floor(Date.now() % 10000));
    setDraftName(kind === 'openAiCompatible' ? 'Ollama (local)' : kindLabels[kind]);
    setDraftKind(kind);
    setDraftBaseUrl(defaultUrls[kind]);
    setDraftModel('');
    setDraftLocalModelId(state?.localModels[0]?.id ?? '');
    setDraftContext('8192');
    setDraftGpuLayers('-1');
    setDraftIdleMinutes('10');
    setDraftApiKey('');
    setFetchedModels([]);
    setMessage('');
    setError('');
  }

  function startEdit(provider: ProviderStatus) {
    setEditingId(provider.id);
    setDraftId(provider.id);
    setDraftName(provider.name);
    setDraftKind(provider.kind);
    setDraftBaseUrl(provider.baseUrl || defaultUrls[provider.kind]);
    setDraftModel(provider.model);
    setDraftLocalModelId(provider.localModelId);
    setDraftContext(String(provider.contextLength));
    setDraftGpuLayers(String(provider.gpuLayers));
    setDraftIdleMinutes(String(provider.idleUnloadMinutes));
    setDraftApiKey('');
    setFetchedModels(testResults[provider.id]?.models ?? []);
    setMessage('');
    setError('');
  }

  async function saveProvider() {
    setBusy('save');
    setError('');
    setMessage('');
    try {
      const next = await command('saveProvider', {
        id: draftId.trim().toLowerCase(),
        name: draftName.trim(),
        kind: draftKind,
        baseUrl: draftBaseUrl.trim(),
        model: draftModel.trim(),
        localModelId: draftLocalModelId,
        contextLength: Number(draftContext) || 8192,
        gpuLayers: draftGpuLayers === '' ? -1 : Number(draftGpuLayers),
        idleUnloadMinutes: Number(draftIdleMinutes) || 0,
        apiKey: draftApiKey,
      });
      if (next?.providers) setState(next);
      setDraftApiKey('');
      setEditingId(null);
      setMessage('Provider saved. API keys are encrypted with Windows DPAPI.');
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  async function setActive(id: string) {
    setBusy(`active:${id}`);
    setError('');
    try {
      const next = await command('setActive', { id });
      if (next?.providers) setState(next);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  async function testConnection(id: string) {
    setBusy(`test:${id}`);
    setError('');
    try {
      const res = await command('testConnection', { id });
      setTestResults(prev => ({ ...prev, [id]: res }));
      if (editingId === id && Array.isArray(res?.models)) setFetchedModels(res.models);
    } catch (reason) {
      setTestResults(prev => ({ ...prev, [id]: { ok: false, message: reason instanceof Error ? reason.message : String(reason), latencyMs: 0 } }));
    } finally {
      setBusy('');
    }
  }

  async function clearKey(id: string) {
    setBusy(`clearKey:${id}`);
    setError('');
    try {
      const next = await command('clearApiKey', { id });
      if (next?.providers) setState(next);
      setMessage('Stored API key removed.');
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  async function removeProvider(id: string) {
    setRemovingId(null);
    setBusy(`delete:${id}`);
    setError('');
    try {
      const next = await command('deleteProvider', { id });
      if (next?.providers) setState(next);
      if (editingId === id) setEditingId(null);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  async function unloadLocal() {
    setBusy('unload');
    setError('');
    try {
      const next = await command('unloadLocal');
      if (next?.providers) setState(next);
      setMessage('Local language model unloaded.');
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason));
    } finally {
      setBusy('');
    }
  }

  const removingProvider = state?.providers.find(p => p.id === removingId) ?? null;

  return <div className="page-stack">
    {error && <Notice tone="danger">{error}</Notice>}
    {message && <Notice tone="success">{message}</Notice>}

    <Card
      title="AI providers"
      description="Choose a local GGUF model or connect an external AI service (Ollama, LM Studio, OpenRouter, OpenAI, Anthropic, Google Gemini). API keys are encrypted with Windows DPAPI and never stored in repositories or diagnostics."
      actions={<div className="row">
        {openLanguageModels && <Button onClick={openLanguageModels}><Icon name="download" size={16} />Language models</Button>}
        <Button variant="primary" onClick={() => startNew('openAiCompatible')}><Icon name="plus" size={16} />Add provider</Button>
      </div>}
    >
      {!state ? <p role="status">Loading AI providers…</p> : <div className="stack">
        {state.loadedLocalModelName && <Notice>
          <div className="row">
            <span>Loaded in memory: <strong>{state.loadedLocalModelName}</strong></span>
            <Button busy={busy === 'unload'} onClick={() => void unloadLocal()}><Icon name="stop" size={15} />Unload model</Button>
          </div>
        </Notice>}
        {state.providers.map(provider => {
          const test = testResults[provider.id];
          return <Card key={provider.id} title={provider.name} description={kindLabels[provider.kind]}
            actions={<div className="row">
              {provider.isActive ? <Badge tone="success">Active</Badge>
                : <Button disabled={!!busy} busy={busy === `active:${provider.id}`} onClick={() => void setActive(provider.id)}>Use provider</Button>}
              <Button disabled={!!busy} busy={busy === `test:${provider.id}`} onClick={() => void testConnection(provider.id)}>Test connection</Button>
              {provider.kind !== 'plugin' && <Button disabled={!!busy} onClick={() => startEdit(provider)}>Configure</Button>}
              {provider.kind !== 'plugin' && state.providers.length > 1 && <Button variant="danger" disabled={!!busy} onClick={() => setRemovingId(provider.id)}>Remove</Button>}
            </div>}>
            <div className="stack">
              <StatusText tone={provider.available ? 'success' : 'muted'}>
                {provider.statusMessage || (provider.available ? 'Ready' : 'Not configured')}
              </StatusText>
              {provider.kind === 'plugin' && <p className="subtle">
                {provider.model ? `Model: ${provider.model} · ` : ''}Managed by its Marketplace add-on. Open Development to sign in or manage its session.
              </p>}
              {provider.kind !== 'localGguf' && provider.kind !== 'plugin' && <p className="subtle">
                {provider.baseUrl}{provider.model ? ` · Model: ${provider.model}` : ''}
                {provider.hasApiKey ? ` · API key saved (${provider.apiKeyHint})` : provider.kind !== 'openAiCompatible' ? ' · No API key saved' : ''}
              </p>}
              {provider.kind === 'localGguf' && <p className="subtle">
                Context: {provider.contextLength.toLocaleString()} tokens · GPU layers: {provider.gpuLayers < 0 ? 'Auto' : provider.gpuLayers} · Auto-unload: {provider.idleUnloadMinutes > 0 ? `${provider.idleUnloadMinutes} min` : 'Disabled'}
                {state.engineInstalled ? ' · llama.cpp runtime installed' : ' · Runtime downloads on first use'}
              </p>}
              {test && <StatusText tone={test.ok ? 'success' : 'danger'} live>
                {test.message}{test.latencyMs > 0 ? ` (${test.latencyMs} ms)` : ''}
              </StatusText>}
            </div>
          </Card>;
        })}
      </div>}
    </Card>

    {editingId && <Card title={editingId === '__new__' ? 'Add AI provider' : `Configure ${draftName || draftId}`}>
      <div className="stack">
        <Field label="Provider type">
          <Select value={draftKind} disabled={editingId !== '__new__'} onValueChange={value => {
            const next = value as ProviderKind;
            setDraftKind(next);
            setDraftBaseUrl(defaultUrls[next]);
            if (editingId === '__new__') setDraftName(kindLabels[next]);
          }}>
            {Object.entries(kindLabels).filter(([id]) => id !== 'plugin').map(([id, label]) => <SelectOption key={id} value={id}>{label}</SelectOption>)}
          </Select>
        </Field>
        {editingId === '__new__' && <Field label="Provider ID" hint="Lowercase letters, numbers, dashes, underscores, or dots.">
          <Input value={draftId} onChange={event => setDraftId(event.target.value)} maxLength={60} />
        </Field>}
        <Field label="Display name">
          <Input value={draftName} onChange={event => setDraftName(event.target.value)} maxLength={80} />
        </Field>
        {draftKind === 'localGguf' ? <>
          <Field label="Installed local model">
            <Select value={draftLocalModelId || (state?.localModels[0]?.id ?? '')} onValueChange={setDraftLocalModelId}>
              {(state?.localModels ?? []).length === 0 && <SelectOption value="">No local language models installed</SelectOption>}
              {(state?.localModels ?? []).map(m => <SelectOption key={m.id} value={m.id}>{`${m.name} (${formatSize(m.bytes)})`}</SelectOption>)}
            </Select>
          </Field>
          <div className="split-grid">
            <Field label="Context length (tokens)">
              <Input type="number" min={1024} max={131072} value={draftContext} onChange={event => setDraftContext(event.target.value)} />
            </Field>
            <Field label="GPU layers (-1 for auto)">
              <Input type="number" min={-1} max={256} value={draftGpuLayers} onChange={event => setDraftGpuLayers(event.target.value)} />
            </Field>
          </div>
          <Field label="Idle auto-unload (minutes, 0 to disable)">
            <Input type="number" min={0} max={240} value={draftIdleMinutes} onChange={event => setDraftIdleMinutes(event.target.value)} />
          </Field>
        </> : <>
          <Field label="Endpoint base URL" hint="HTTPS required, except localhost / 127.0.0.1 for local servers.">
            <Input value={draftBaseUrl} onChange={event => setDraftBaseUrl(event.target.value)} placeholder={defaultUrls[draftKind]} />
          </Field>
          <Field label="Model name" hint="Enter a model ID or choose one returned by Test connection.">
            <Input value={draftModel} onChange={event => setDraftModel(event.target.value)} placeholder="e.g. gpt-4o, claude-sonnet-4-20250514, gemini-2.5-pro, qwen2.5-coder:7b" />
          </Field>
          {fetchedModels.length > 0 && <Field label="Models reported by endpoint">
            <Select value={fetchedModels.includes(draftModel) ? draftModel : fetchedModels[0]} onValueChange={setDraftModel}>
              {fetchedModels.map(m => <SelectOption key={m} value={m}>{m}</SelectOption>)}
            </Select>
          </Field>}
          <Field label="API key (stored encrypted via DPAPI)" hint="Leave blank to keep the currently saved key.">
            <Input type="password" value={draftApiKey} onChange={event => setDraftApiKey(event.target.value)} placeholder="Paste API key" autoComplete="off" />
          </Field>
          {editingId !== '__new__' && state?.providers.find(p => p.id === editingId)?.hasApiKey && <div className="row">
            <Button variant="danger" busy={busy === `clearKey:${editingId}`} onClick={() => void clearKey(editingId)}>Clear saved API key</Button>
          </div>}
        </>}
        <div className="row">
          <Button variant="primary" busy={busy === 'save'} onClick={() => void saveProvider()}>Save provider</Button>
          <Button disabled={!!busy} onClick={() => setEditingId(null)}>Cancel</Button>
        </div>
      </div>
    </Card>}

    <ConfirmDialog
      open={!!removingProvider}
      title={`Remove ${removingProvider?.name ?? 'provider'}?`}
      confirmLabel="Remove"
      description="This removes the provider configuration and any saved DPAPI API key for it."
      onClose={() => setRemovingId(null)}
      onConfirm={() => { if (removingProvider) void removeProvider(removingProvider.id); }}
    />
  </div>;
}

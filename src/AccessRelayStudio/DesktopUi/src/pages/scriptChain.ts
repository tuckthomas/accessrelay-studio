export type ChainStep =
  | { kind: 'sound'; soundId: string; label: string; waitAfterMs: number }
  | {
      kind: 'pluginLua';
      pluginId: string;
      pluginName: string;
      actionId: string;
      label: string;
      source: string;
      tuning?: Record<string, number>;
      waitAfterMs: number;
    }
  | {
      kind: 'pluginTrigger';
      pluginId: string;
      pluginName: string;
      actionId: string;
      label: string;
      holdMode: 'whileHeld' | 'pulse';
      minHoldMs: number;
      waitAfterMs: number;
    }
  | {
      kind: 'luaSnippet';
      scriptId?: string;
      label: string;
      source: string;
      tuning?: Record<string, number>;
      waitAfterMs: number;
    }
  | {
      kind: 'delay';
      durationMs: number;
    };

type SerializedChainStep = {
  kind: ChainStep['kind'];
  pluginId?: string;
  pluginName?: string;
  actionId?: string;
  label?: string;
  soundId?: string;
  scriptId?: string;
  holdMode?: 'whileHeld' | 'pulse';
  minHoldMs?: number;
  durationMs?: number;
  waitAfterMs?: number;
};

const chainHeaderPrefix = '-- @accessrelay-chain: ';

function indentBlock(source: string, spaces = 4): string {
  const pad = ' '.repeat(spaces);
  return source
    .replaceAll('\r\n', '\n')
    .trimEnd()
    .split('\n')
    .map(line => (line.length === 0 ? '' : pad + line))
    .join('\n');
}

function clampMs(value: number | undefined, fallback: number, min = 0, max = 10000): number {
  if (typeof value !== 'number' || !Number.isFinite(value)) return fallback;
  return Math.max(min, Math.min(max, Math.round(value)));
}

function serializeHeader(steps: ChainStep[]): SerializedChainStep[] {
  return steps.map(step => {
    if (step.kind === 'sound') {
      return { kind: 'sound', soundId: step.soundId, label: step.label.replace(/[\r\n]/g, ' '), waitAfterMs: clampMs(step.waitAfterMs, 0, 0, 5000) };
    }
    if (step.kind === 'delay') {
      return { kind: 'delay', durationMs: clampMs(step.durationMs, 50, 1, 10000) };
    }
    if (step.kind === 'pluginTrigger') {
      return {
        kind: 'pluginTrigger',
        pluginId: step.pluginId,
        pluginName: step.pluginName,
        actionId: step.actionId,
        label: step.label,
        holdMode: step.holdMode === 'pulse' ? 'pulse' : 'whileHeld',
        minHoldMs: clampMs(step.minHoldMs, 80, 10, 4000),
        waitAfterMs: clampMs(step.waitAfterMs, 0, 0, 5000),
      };
    }
    if (step.kind === 'pluginLua') {
      return {
        kind: 'pluginLua',
        pluginId: step.pluginId,
        pluginName: step.pluginName,
        actionId: step.actionId,
        label: step.label,
        waitAfterMs: clampMs(step.waitAfterMs, 0, 0, 5000),
      };
    }
    return {
      kind: 'luaSnippet',
      scriptId: step.scriptId,
      label: step.label,
      waitAfterMs: clampMs(step.waitAfterMs, 0, 0, 5000),
    };
  });
}

export function buildChainedLua(steps: ChainStep[]): { source: string; tuning: Record<string, number> } {
  const tuning: Record<string, number> = {};
  const header = serializeHeader(steps);
  const lines: string[] = [
    `${chainHeaderPrefix}${JSON.stringify(header)}`,
    '-- Built with AccessRelay Studio Script Builder.',
    '',
  ];

  steps.forEach((step, index) => {
    const number = index + 1;
    if (step.kind === 'delay') {
      const ms = clampMs(step.durationMs, 50, 1, 10000);
      lines.push(`-- Step ${number}: Wait ${ms} ms`);
      lines.push(`wait(${ms})`);
      lines.push('');
      return;
    }

    if (step.kind === 'pluginTrigger') {
      const minHoldMs = clampMs(step.minHoldMs, 80, 10, 4000);
      lines.push(`-- Step ${number}: ${step.label}`);
      lines.push('do');
      if (step.holdMode === 'pulse') {
        lines.push(`    action.trigger(${JSON.stringify(step.pluginId)}, ${JSON.stringify(step.actionId)}, true)`);
        lines.push(`    wait(${minHoldMs})`);
        lines.push(`    action.trigger(${JSON.stringify(step.pluginId)}, ${JSON.stringify(step.actionId)}, false)`);
        lines.push('    output.clear()');
      } else {
        lines.push('    local trigger = input.trigger()');
        lines.push(`    action.trigger(${JSON.stringify(step.pluginId)}, ${JSON.stringify(step.actionId)}, true)`);
        lines.push(`    wait(${minHoldMs})`);
        lines.push('    while input.down(trigger) and elapsed() < 4000 do');
        lines.push('        wait(0)');
        lines.push('    end');
        lines.push(`    action.trigger(${JSON.stringify(step.pluginId)}, ${JSON.stringify(step.actionId)}, false)`);
        lines.push('    output.clear()');
      }
      lines.push('end');
      if (step.waitAfterMs > 0) lines.push(`wait(${clampMs(step.waitAfterMs, 0, 0, 5000)})`);
      lines.push('');
      return;
    }

    if (step.kind === 'sound') {
      lines.push(`-- Step ${number}: Play sound`);
      lines.push(`action.sound(${JSON.stringify(step.soundId)})`);
      if (step.waitAfterMs > 0) lines.push(`wait(${clampMs(step.waitAfterMs, 0, 0, 5000)})`);
      lines.push('');
      return;
    }

    if (step.tuning) {
      for (const [key, value] of Object.entries(step.tuning)) {
        if (typeof value === 'number' && Number.isFinite(value)) tuning[key] = value;
      }
    }
    lines.push(`-- Step ${number}: ${step.label}`);
    lines.push('do');
    const body = indentBlock(step.source || '');
    if (body) lines.push(body);
    lines.push('end');
    if (step.waitAfterMs > 0) lines.push(`wait(${clampMs(step.waitAfterMs, 0, 0, 5000)})`);
    lines.push('');
  });

  if (steps.length === 0) {
    lines.push('output.clear()');
  }

  return { source: lines.join('\n').trimEnd() + '\n', tuning };
}

export function isChainedLua(source?: string | null): boolean {
  return typeof source === 'string' && source.startsWith(chainHeaderPrefix);
}

export function parseChainedLua(
  source: string | null | undefined,
  pluginActions: any[],
  savedScripts: any[],
): ChainStep[] | null {
  if (!source || !source.startsWith(chainHeaderPrefix)) return null;
  const firstLineEnd = source.indexOf('\n');
  const rawHeader = (firstLineEnd >= 0 ? source.slice(0, firstLineEnd) : source).slice(chainHeaderPrefix.length).trim();
  let parsed: unknown;
  try {
    parsed = JSON.parse(rawHeader);
  } catch {
    return null;
  }
  if (!Array.isArray(parsed)) return null;

  const steps: ChainStep[] = [];
  for (const item of parsed as SerializedChainStep[]) {
    if (!item || typeof item !== 'object') return null;
    if (item.kind === 'sound' && typeof item.soundId === 'string') {
      steps.push({ kind: 'sound', soundId: item.soundId, label: String(item.label || 'Sound'), waitAfterMs: clampMs(item.waitAfterMs, 0, 0, 5000) });
      continue;
    }
    if (item.kind === 'delay') {
      steps.push({ kind: 'delay', durationMs: clampMs(item.durationMs, 50, 1, 10000) });
      continue;
    }
    if (item.kind === 'pluginTrigger' && item.pluginId && item.actionId) {
      const meta = pluginActions.find(action => action.pluginId === item.pluginId && action.id === item.actionId);
      steps.push({
        kind: 'pluginTrigger',
        pluginId: item.pluginId,
        pluginName: item.pluginName || meta?.pluginName || item.pluginId,
        actionId: item.actionId,
        label: item.label || meta?.label || item.actionId,
        holdMode: item.holdMode === 'pulse' ? 'pulse' : 'whileHeld',
        minHoldMs: clampMs(item.minHoldMs, 80, 10, 4000),
        waitAfterMs: clampMs(item.waitAfterMs, 0, 0, 5000),
      });
      continue;
    }
    if (item.kind === 'pluginLua' && item.pluginId && item.actionId) {
      // An action can move to another add-on. Show and save its current owner.
      const meta = pluginActions.find(action => (action.pluginId === item.pluginId || action.formerPluginId === item.pluginId) && action.id === item.actionId);
      const moved = meta && meta.pluginId !== item.pluginId;
      steps.push({
        kind: 'pluginLua',
        pluginId: meta?.pluginId ?? item.pluginId,
        pluginName: (moved ? meta.pluginName : item.pluginName || meta?.pluginName) || item.pluginId,
        actionId: item.actionId,
        label: item.label || meta?.label || item.actionId,
        source: meta?.source || '',
        tuning: meta?.tuning && typeof meta.tuning === 'object' ? { ...meta.tuning } : undefined,
        waitAfterMs: clampMs(item.waitAfterMs, 0, 0, 5000),
      });
      continue;
    }
    if (item.kind === 'luaSnippet') {
      const saved = item.scriptId ? savedScripts.find(script => script.id === item.scriptId) : null;
      steps.push({
        kind: 'luaSnippet',
        scriptId: item.scriptId,
        label: item.label || saved?.name || 'Lua script',
        source: saved?.source || '',
        tuning: saved?.tuning && typeof saved.tuning === 'object' ? { ...saved.tuning } : undefined,
        waitAfterMs: clampMs(item.waitAfterMs, 0, 0, 5000),
      });
      continue;
    }
    return null;
  }
  return steps;
}

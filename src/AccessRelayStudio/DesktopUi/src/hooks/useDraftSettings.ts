import { useCallback, useEffect, useRef, useState } from 'react';
import { useUnsavedChanges } from '../ui';

export function stableEqual(a: unknown, b: unknown): boolean {
  if (Object.is(a, b)) return true;
  if (typeof a !== typeof b || a === null || b === null || typeof a !== 'object') return false;
  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) return false;
    return a.every((item, index) => stableEqual(item, b[index]));
  }
  const objA = a as Record<string, unknown>;
  const objB = b as Record<string, unknown>;
  const keysA = Object.keys(objA).sort();
  const keysB = Object.keys(objB).sort();
  if (keysA.length !== keysB.length) return false;
  return keysA.every((key, index) => key === keysB[index] && stableEqual(objA[key], objB[key]));
}

export function useDraftSettings<T>(saved: T, options?: { resetKey?: string | number; registerUnsaved?: boolean }) {
  const register = options?.registerUnsaved !== false;
  const [draft, setDraft] = useState<T>(() => structuredClone(saved));
  const [baseline, setBaseline] = useState<T>(() => structuredClone(saved));
  const previousResetKey = useRef(options?.resetKey);
  const dirty = !stableEqual(draft, baseline);
  useUnsavedChanges(register && dirty);

  useEffect(() => {
    const keyChanged = options?.resetKey !== previousResetKey.current;
    if (keyChanged) previousResetKey.current = options?.resetKey;
    if (keyChanged || (!dirty && !stableEqual(saved, baseline))) {
      const next = structuredClone(saved);
      setDraft(next);
      setBaseline(structuredClone(saved));
    }
  }, [saved, options?.resetKey]);

  const reset = useCallback(() => {
    const next = structuredClone(saved);
    setDraft(next);
    setBaseline(structuredClone(saved));
  }, [saved]);

  const markSaved = useCallback((next: T) => {
    setDraft(structuredClone(next));
    setBaseline(structuredClone(next));
  }, []);

  return { draft, setDraft, baseline, dirty, reset, markSaved };
}

/** How long a clip a model wants, in seconds. A missing number means that its maker doesn't say. */
export interface ClipWanted { min?: number | null; max?: number | null; uses?: number | null; text: string }

/** What to change about a saved voice for one model, or nothing when its length suits the model. */
export function clipAdvice(clip: ClipWanted | null | undefined, durationMs = 0) {
  if (!clip || !durationMs) return '';
  // Trimming can leave a clip a few milliseconds off.
  const seconds = durationMs / 1000, slack = 0.05, own = `This voice’s clip is ${seconds.toFixed(1)} seconds long.`;
  if (clip.min && seconds < clip.min - slack) return `${own} This model’s maker recommends at least ${clip.min}.`;
  if (clip.uses && seconds > clip.uses + slack) return `${own} This model uses up to ${clip.uses} of it.`;
  if (clip.max && seconds > clip.max + slack) return `${own} This model’s maker recommends up to ${clip.max}.`;
  return '';
}

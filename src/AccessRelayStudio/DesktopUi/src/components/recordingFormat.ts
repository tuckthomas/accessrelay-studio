export const gigabytes = (bytes: number) => bytes < 1e8 ? `${(bytes / 1e6).toFixed(0)} MB` : `${(bytes / 1e9).toFixed(1)} GB`;
export function duration(seconds: number) {
  const whole = Math.max(0, Math.floor(seconds));
  const [h, m, s] = [Math.floor(whole / 3600), Math.floor(whole / 60) % 60, whole % 60];
  return h ? `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}` : `${m}:${String(s).padStart(2, '0')}`;
}
/** Uses the rate of this recording. Before it has one, the usual Xbox rate of 11.5 GB an hour. */
export function timeLeft(freeBytes: number, reservedBytes: number, current?: { seconds: number; bytes: number } | null) {
  const rate = current && current.seconds > 10 ? current.bytes / current.seconds : 11.5e9 / 3600;
  const minutes = Math.floor(Math.max(0, freeBytes - reservedBytes) / rate / 60);
  return minutes >= 120 ? `about ${Math.floor(minutes / 60)} hours` : `about ${minutes} minutes`;
}

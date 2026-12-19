import { type ReactNode, useEffect, useRef, useState } from 'react';
import { Button, Card, Icon, Notice } from '../ui';

// A read-only, top-down 32-bit BMP produced by DesktopVisionBitmap. Reuse
// the RGBA surface and release each shared mapping immediately after drawing.
function paint(surface: HTMLCanvasElement, context: CanvasRenderingContext2D, bytes: ArrayBuffer, previous?: ImageData) {
  const header = new DataView(bytes);
  const width = header.getInt32(18, true), height = -header.getInt32(22, true);
  if (header.getUint16(0, true) !== 0x4d42 || header.getUint32(10, true) !== 54 ||
    header.getUint16(28, true) !== 32 || width < 1 || height < 1 || bytes.byteLength !== 54 + width * height * 4)
    throw new Error('Unexpected preview format.');
  if (!previous || previous.width !== width || previous.height !== height) {
    surface.width = width; surface.height = height;
    previous = context.createImageData(width, height);
  }
  const input = new Uint8Array(bytes, 54), output = previous.data;
  for (let i = 0; i < input.length; i += 4) {
    output[i] = input[i + 2]; output[i + 1] = input[i + 1]; output[i + 2] = input[i]; output[i + 3] = 255;
  }
  context.putImageData(previous, 0, 0);
  return previous;
}

type SharedFrame = MessageEvent & { additionalData?: { type: string; id: string }; getBuffer(): ArrayBuffer };

function PreviewSurface({ url, label }: { url: string; label: string }) {
  const surface = useRef<HTMLCanvasElement>(null);
  const enqueue = useRef<((next: string) => void) | null>(null);
  const [fallback, setFallback] = useState(() => !window.chrome?.webview?.releaseBuffer);
  useEffect(() => {
    const canvas = surface.current, web = window.chrome?.webview;
    if (fallback || !canvas || !web?.releaseBuffer) return;
    const context = canvas.getContext('2d', { alpha: false });
    if (!context) { setFallback(true); return; }
    let image: ImageData | undefined, pending: string | undefined, current = '', latest = '';
    let disposed = false, timer = 0;
    const cleanup = () => {
      window.clearTimeout(timer);
      canvas.removeEventListener('contextlost', failed);
      web.removeEventListener('sharedbufferreceived', receive);
      web.removeEventListener('message', response);
    };
    const failed = () => {
      cleanup();
      if (!disposed) setFallback(true);
    };
    const send = () => {
      if (!latest || pending || disposed) return;
      current = latest; latest = '';
      pending = crypto.randomUUID();
      timer = window.setTimeout(failed, 2000);
      try { web.postMessage({ protocol: 1, method: 'app.previewFrame', id: pending }); }
      catch { failed(); }
    };
    const response = ({ data }: MessageEvent) => {
      if (pending && data?.type === 'response' && data.id === pending && !data.ok) failed();
    };
    const receive = (message: MessageEvent) => {
      const event = message as SharedFrame;
      if (!pending || event.additionalData?.type !== 'gameplayPreview' || event.additionalData.id !== pending) return;
      window.clearTimeout(timer);
      pending = undefined;
      try {
        const bytes = event.getBuffer();
        try {
          if (disposed) { cleanup(); return; }
          image = paint(canvas, context, bytes, image);
          canvas.dataset.frame = current;
        } finally { web.releaseBuffer!(bytes); }
        send();
      } catch { failed(); }
    };
    canvas.addEventListener('contextlost', failed);
    web.addEventListener('sharedbufferreceived', receive);
    web.addEventListener('message', response);
    enqueue.current = next => { latest = next; send(); };
    return () => {
      disposed = true; enqueue.current = null;
      // Retain the listener only long enough to release an already posted frame.
      if (!pending) cleanup();
    };
  }, [fallback]);
  useEffect(() => { enqueue.current?.(url); }, [url]);
  return fallback ? <img src={url} alt={label} /> : <canvas ref={surface} role="img" aria-label={label} />;
}

export interface GameplayWindowControls {
  detached?: boolean;
  detach?: () => Promise<any>;
  attach?: () => Promise<any>;
}

/** A presentation of the shared native capture session; this component never starts a worker. */
export function GameplayPreview({ status = {}, actions, window: captureWindow = {}, onError }: {
  status?: any; actions?: ReactNode; window?: GameplayWindowControls; onError?: (message: string) => void;
}) {
  const session = status.session ?? {}, bringBack = captureWindow.detached || !captureWindow.detach;
  const signal = status.preview?.signal, region = signal?.acquired ? signal.region : null;
  const move = async () => {
    try { await (bringBack ? captureWindow.attach?.() : captureWindow.detach?.()); }
    catch (error) { onError?.(error instanceof Error ? error.message : String(error)); }
  };
  if (status.xbox?.direct) return <div className="button-group">
    {actions}
    {captureWindow.attach && (captureWindow.detached || !captureWindow.detach) &&
      <Button onClick={() => void move()}>Close preview</Button>}
    {session.captureFailed && <Notice tone="danger">{session.message || 'Xbox capture stopped.'}</Notice>}
  </div>;
  return <Card className="remote-play-preview" title="Gameplay capture" actions={<div className="button-group">
    {actions}
    {(captureWindow.detach || captureWindow.attach) && <Button onClick={() => void move()}>
      <Icon name={bringBack ? 'arrowLeft' : 'arrowUpRight'} size={17} />{bringBack ? 'Bring back' : 'Detach'}
    </Button>}
  </div>}>
    <div className="remote-play-stage">{captureWindow.detached
      ? <p className="subtle">Capture is open in a separate window.</p>
      : status.preview?.url ? <div className="remote-play-picture" style={{ aspectRatio: `${status.preview.sourceWidth} / ${status.preview.sourceHeight}` }}>
        <PreviewSurface url={status.preview.url} label={session.running ? 'Live gameplay capture' : 'Last captured gameplay preview'} />
        {region && <svg viewBox="0 0 1000 1000" preserveAspectRatio="none" className="remote-play-signal" role="img" aria-label="Detected signal region">
          <rect x={region.left * 1000} y={region.top * 1000} width={region.width * 1000} height={region.height * 1000}
            fill="none" stroke="var(--accent)" strokeWidth={2} vectorEffect="non-scaling-stroke" /></svg>}
      </div>
        : <p className="subtle">{status.xbox?.direct ? 'Connect to your Xbox and start capture.' : 'Select a window and start capture.'}</p>}</div>
    <div className="remote-play-preview-details">{status.preview?.sourceWidth ? `${status.preview.sourceWidth} × ${status.preview.sourceHeight}` : ''}</div>
    {session.captureFailed && <Notice tone="danger">{session.message || 'The selected window could not be captured.'}</Notice>}
  </Card>;
}

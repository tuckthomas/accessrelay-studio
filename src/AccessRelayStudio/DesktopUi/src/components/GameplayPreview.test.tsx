// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { GameplayPreview } from './GameplayPreview';

const url = (n: number) => 'https://media.accessrelay.test/vision/preview?v=' + n;
const view = (n: number) => <GameplayPreview status={{ session: { running: true },
  preview: { sourceWidth: 2, sourceHeight: 1, url: url(n) } }} />;
const post = vi.fn(), release = vi.fn(), draw = vi.fn();
const allocate = vi.fn((width: number, height: number) => ({ width, height, data: new Uint8ClampedArray(width * height * 4) }));
const events = new EventTarget();
function deliver(id: string, broken = false) {
  const buffer = new ArrayBuffer(62), header = new DataView(buffer);
  header.setUint16(0, 0x4d42, true);
  header.setUint32(10, 54, true);
  header.setInt32(18, 2, true);
  header.setInt32(22, -1, true);
  header.setUint16(28, broken ? 24 : 32, true);
  new Uint8Array(buffer, 54).set([3, 2, 1, 0, 10, 20, 30, 0]);
  events.dispatchEvent(Object.assign(new Event('sharedbufferreceived'),
    { additionalData: { type: 'gameplayPreview', id }, getBuffer: () => buffer }));
  return buffer;
}
beforeEach(() => {
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(
    { putImageData: draw, createImageData: allocate } as unknown as CanvasRenderingContext2D);
  vi.stubGlobal('chrome', { webview: { postMessage: post, releaseBuffer: release,
    addEventListener: events.addEventListener.bind(events), removeEventListener: events.removeEventListener.bind(events) } });
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  vi.clearAllMocks();
});

it('uses one surface, skips superseded updates and releases read-only mappings', () => {
  const ui = render(view(1));
  const canvas = screen.getByRole('img', { name: 'Live gameplay capture' });
  ui.rerender(view(2)); ui.rerender(view(3));
  expect(post).toHaveBeenCalledTimes(1);
  expect(post.mock.calls[0][0].method).toBe('app.previewFrame');
  deliver('different-request');
  expect(draw).not.toHaveBeenCalled();
  const one = deliver(post.mock.calls[0][0].id);
  const two = deliver(post.mock.calls[1][0].id);
  expect(release.mock.calls).toEqual([[one], [two]]);
  expect(screen.getByRole('img')).toBe(canvas);
  expect(canvas.dataset.frame).toBe(url(3));
  expect(allocate).toHaveBeenCalledOnce();
  expect(draw).toHaveBeenCalledTimes(2);
  expect(Array.from(draw.mock.calls[0][0].data)).toEqual([1, 2, 3, 255, 30, 20, 10, 255]);
});

it('releases a late response after detaching without touching the old surface', () => {
  const ui = render(view(4));
  ui.unmount();
  deliver(post.mock.calls[0][0].id);
  expect(release).toHaveBeenCalledOnce();
  expect(draw).not.toHaveBeenCalled();
});

it('keeps the original accessible preview on an unsupported frame format', async () => {
  render(view(5));
  deliver(post.mock.calls[0][0].id, true);
  const image = await screen.findByAltText('Live gameplay capture');
  expect(image.getAttribute('src')).toBe(url(5));
  expect(release).toHaveBeenCalledOnce();
  expect(draw).not.toHaveBeenCalled();
});

it('restores image updates after a lost drawing context', async () => {
  const ui = render(view(6));
  deliver(post.mock.calls[0][0].id);
  screen.getByRole('img').dispatchEvent(new Event('contextlost'));
  await screen.findByAltText('Live gameplay capture');
  ui.rerender(view(7));
  expect(screen.getByRole('img').getAttribute('src')).toBe(url(7));
  expect(post).toHaveBeenCalledTimes(1);
  expect(release).toHaveBeenCalledTimes(1);
});

it('keeps the original image when the native runtime refuses a buffer', async () => {
  render(view(8));
  const id = post.mock.calls[0][0].id;
  events.dispatchEvent(new MessageEvent('message', { data: { type: 'response', id, ok: false } }));
  expect((await screen.findByAltText('Live gameplay capture')).getAttribute('src')).toBe(url(8));
  expect(draw).not.toHaveBeenCalled();
});

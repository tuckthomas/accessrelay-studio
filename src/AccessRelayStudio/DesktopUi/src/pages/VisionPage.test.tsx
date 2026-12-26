// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { VisionPage } from './VisionPage';

afterEach(cleanup);

it('shows native stream readings without a game add-on or overlay controls', () => {
  const command = vi.fn();
  render(<VisionPage state={{ settingsProfileId: 'profile' }} command={command}
    status={{ xbox: { direct: true }, streamTelemetry: { direct: { rttMs: 10, jitterMs: 3, decodeMs: 1.1, fps: 59.9 } } }} />);
  expect(screen.getByText('ICE RTT')).toBeTruthy();
  expect(screen.getByText('59.9 FPS')).toBeTruthy();
  fireEvent.click(screen.getByText('Monitoring settings'));
  expect(screen.queryByLabelText('Statistics region left (%)')).toBeNull();
  expect(command).not.toHaveBeenCalled();
});

it('saves the telemetry fields only and rejects a region outside the picture', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const state = { settingsProfileId: 'profile', settings: { correctionMs: -13, pluginAssistance: { enabled: true } } };
  render(<VisionPage state={state} command={command} status={{}} />);
  fireEvent.click(screen.getByText('Monitoring settings'));
  const left = screen.getByLabelText('Statistics region left (%)');
  fireEvent.change(left, { target: { value: '80' } });
  const save = screen.getByRole('button', { name: 'Save monitoring settings' });
  expect(save).toHaveProperty('disabled', true);
  fireEvent.change(left, { target: { value: '22' } });
  fireEvent.click(screen.getByRole('checkbox', { name: 'Monitor Xbox stream statistics' }));
  fireEvent.click(save);
  await waitFor(() => expect(command).toHaveBeenCalledWith('streamTelemetrySet', {
    profileId: 'profile', streamTelemetry: { enabled: false, region: { left: .22, top: 0, width: .55, height: .22 } },
  }));
  expect(command).toHaveBeenCalledTimes(1);
});

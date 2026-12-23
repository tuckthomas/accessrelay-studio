import { createContext, useContext, useEffect, useMemo, useRef, useState } from 'react';

type Announcement = { polite: string; alert: string; commandError: string; sequence: number; narration?: string };
const empty: Announcement = { polite: '', alert: '', commandError: '', sequence: 0 };
export const AnnouncementContext = createContext(empty);

// Compare semantic transitions, not frame counters, audio levels or timings.
export function useStatusAnnouncements(ready: boolean, controller: any, voice: any, vision: any, commandError: string) {
  const previous = useRef<ReturnType<typeof observe> | null>(null);
  const [announcement, setAnnouncement] = useState(empty);
  useEffect(() => {
    if (!ready) return;
    const current = observe(controller, voice, vision, commandError), before = previous.current;
    previous.current = current;
    if (!before) {
      const alert = [...new Set([current.commandRecognitionError, current.feedbackError, current.voiceError, current.visionError, commandError].filter(Boolean))].join(' ');
      if (alert) setAnnouncement(value => ({ polite: '', alert, commandError, sequence: value.sequence + 1 }));
      return;
    }
    const polite: string[] = [], alerts: string[] = [];
    const recordingChanged = current.voicePhase !== before.voicePhase && (current.voicePhase === 'recording' || before.voicePhase === 'recording');
    if (current.commandRecognitionError && current.commandRecognitionError !== before.commandRecognitionError) alerts.push(current.commandRecognitionError);
    if (current.commandPhase !== before.commandPhase) polite.push(current.commandPhase === 'starting' ? 'Starting local voice commands.' : current.commandPhase === 'learning' ? 'Recording a personal sound template.' : current.commandPhase === 'listening' ? 'Local voice commands are listening.' : 'Local voice commands stopped.');
    if (current.feedbackError && current.feedbackError !== before.feedbackError) alerts.push(current.feedbackError);
    if (current.connected !== before.connected) polite.push(current.connected ? 'Controller connected.' : 'Controller disconnected.');
    if (current.voiceError && current.voiceError !== before.voiceError) alerts.push(current.voiceError);
    else if (current.voicePhase !== before.voicePhase && !recordingChanged) polite.push(current.voicePhase === 'starting' ? 'Starting voice processing.'
      : current.voicePhase === 'switching' ? 'Switching voice profile.'
      : current.voicePhase === 'running' ? 'Voice processing is live.' : 'Voice processing stopped.');
    const hasVoiceNotice = !current.voiceError && current.voicePhase === 'running' && current.voicePhase === before.voicePhase
      && current.voiceMessage !== before.voiceMessage && current.voiceMessage;
    if (current.visionError && current.visionError !== before.visionError) alerts.push(current.visionError);
    else if (current.running !== before.running) polite.push(current.running ? 'Capture started.' : 'Capture stopped.');
    if (current.modelReady && !before.modelReady) polite.push('Vision model ready.');
    if (current.armed !== before.armed) polite.push(current.armed ? 'Vision assistance is on.' : 'Vision assistance is off.');
    if (current.recording !== before.recording) polite.push(current.recording ? 'Training clip recording started.' : 'Training clip recording stopped.');
    // Automatic speech uses the known status phrases only. Raw device errors,
    // add-on notices and paths stay in the existing accessible live regions.
    const safe = polite.join(' ');
    // Spoken narration would be recorded through speakers, or talk over the playback that follows.
    if (recordingChanged && !current.voiceError) polite.push(current.voicePhase === 'recording' ? 'Recording your voice.' : 'Voice recording stopped.');
    if (hasVoiceNotice) polite.push(current.voiceMessage);
    if (current.notice && current.notice !== before.notice) polite.push(current.notice);
    if (commandError && commandError !== before.commandError) alerts.push(commandError);
    if (polite.length || alerts.length || commandError !== before.commandError) setAnnouncement(value => ({
      polite: [...new Set(polite)].join(' '), alert: [...new Set(alerts)].join(' '), commandError, sequence: value.sequence + 1,
      narration: alerts.length ? 'Studio needs your attention. Check the message on screen.' : safe
    }));
  }, [ready, controller, voice, vision, commandError]);
  return useMemo(() => ({ ...announcement, commandError }), [announcement, commandError]);
}

function observe(controller: any, voice: any, vision: any, commandError: string) {
  const session = vision.session || {};
  return {
    connected: !!controller.connected,
    feedbackError: String(controller.feedback?.error || ''),
    commandPhase: voice.commands?.recognition?.running ? (voice.commands.recognition.ready === false ? 'starting' : voice.commands.recognition.learning ? 'learning' : voice.commands?.output?.enabled ? 'listening' : 'stopped') : 'stopped',
    commandRecognitionError: String(voice.commands?.recognition?.error || voice.commands?.error || ''),
    voicePhase: voice.isStarting ? (voice.operation === 'switch' ? 'switching' : 'starting') : voice.isRecording ? 'recording' : voice.isRunning ? 'running' : 'stopped',
    voiceMessage: String(voice.message || ''), voiceError: String(voice.error || voice.clipError || ''),
    running: !!(vision.running || session.running), modelReady: !!session.modelReady,
    armed: !!vision.output?.armed, recording: !!vision.training?.isRecording,
    visionError: session.captureFailed || session.modelLoadFailed || session.sourceStale ? String(session.message || 'Vision observation is unavailable.') : '',
    notice: String(vision.notice || ''), commandError
  };
}

export function LiveAnnouncements() {
  const announcement = useContext(AnnouncementContext);
  const previous = useRef(announcement);
  const [spoken, setSpoken] = useState({ polite: '', alert: '' });
  useEffect(() => {
    // A newly opened modal starts with empty regions, rather than replaying an old
    // announcement. Each modal has its own regions because its background is inert.
    if (previous.current === announcement) return;
    previous.current = announcement;
    setSpoken({ polite: '', alert: '' });
    const timer = window.setTimeout(() => setSpoken(announcement), 50);
    return () => window.clearTimeout(timer);
  }, [announcement]);
  return <div className="sr-only" data-status-announcer="">
    <div role="status" aria-label="Studio status updates" aria-live="polite" aria-atomic="true">{spoken.polite}</div>
    <div role="alert" aria-label="Studio errors" aria-live="assertive" aria-atomic="true">{spoken.alert}</div>
  </div>;
}

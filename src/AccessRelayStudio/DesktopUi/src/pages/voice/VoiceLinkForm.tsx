import { useState } from 'react';
import { Button, Field, Icon, Input, Notice } from '../../ui';

export interface VoiceLinks { installed: boolean; downloadMegabytes: number }

/** Gets the audio of a YouTube video in place of a file. */
export function VoiceLinkForm({ action, links, busy, blocked, run }: {
  action: 'clipLink' | 'datasetLink';
  links: VoiceLinks;
  busy: string;
  blocked: boolean;
  run: (action: string, args?: any) => Promise<any>;
}) {
  const [url, setUrl] = useState('');
  const ready = links.installed && !blocked && !!url.trim();

  async function add() {
    if (ready && await run(action, { url })) setUrl('');
  }

  return <section className="voice-link" aria-label="YouTube link">
    <Field label="Or paste a YouTube link" hint="Use your own videos, or ones you have permission to use. YouTube's terms restrict downloading.">
      <div className="voice-link-row">
        <Input type="url" value={url} placeholder="https://www.youtube.com/watch?v=…" disabled={blocked}
          onChange={event => setUrl(event.target.value)}
          onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); void add(); } }} />
        <Button busy={busy === action} disabled={!ready} onClick={() => void add()}><Icon name="download" size={17} />Get audio</Button>
      </div>
    </Field>
    {!links.installed && (
      <Notice title="YouTube links need a one-time download">
        <p>Studio gets yt-dlp and Deno from their official GitHub pages ({links.downloadMegabytes} MB) and keeps yt-dlp up to date.</p>
        <Button className="voice-dataset-download" busy={busy === 'linkInstall'} disabled={blocked} onClick={() => void run('linkInstall')}>
          <Icon name="download" size={17} />Download tools
        </Button>
      </Notice>
    )}
  </section>;
}

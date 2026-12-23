import { useEffect, useState, type ReactNode } from 'react';
import { Button, Disclosure, Icon, Modal, StatusText } from '../../ui';

type ChangeLogData = {
  version: string;
  unreleased: { date: string; text: string }[];
  releases: { version: string; date: string; notes: string }[];
};

// Studio blocks links to other sites, so a link shows only its text.
function inline(text: string): ReactNode[] {
  return text.replace(/\[([^\]]+)\]\([^)]+\)/g, '$1').split(/(\*\*[^*]+\*\*|`[^`]+`)/).map((part, i) =>
    part.startsWith('**') && part.length > 4 ? <strong key={i}>{part.slice(2, -2)}</strong>
      : part.startsWith('`') && part.length > 2 ? <code key={i}>{part.slice(1, -1)}</code> : part);
}

/** Shows the Markdown used in release notes: headings, paragraphs and one level of bullets. */
export function ReleaseNotes({ text }: { text: string }) {
  const blocks: ReactNode[] = [];
  let bullets: string[] = [], paragraph: string[] = [];
  const flush = () => {
    if (paragraph.length) blocks.push(<p key={blocks.length}>{inline(paragraph.join(' '))}</p>);
    if (bullets.length) blocks.push(<ul key={blocks.length}>{bullets.map((item, i) => <li key={i}>{inline(item)}</li>)}</ul>);
    paragraph = []; bullets = [];
  };
  for (const line of text.split('\n')) {
    const heading = /^#{2,4} (.+)$/.exec(line), bullet = /^[-*] (.+)$/.exec(line);
    if (heading) { flush(); blocks.push(<h3 key={blocks.length}>{inline(heading[1])}</h3>); }
    else if (bullet) { if (paragraph.length) flush(); bullets.push(bullet[1]); }
    else if (!line.trim()) flush();
    else if (bullets.length) bullets[bullets.length - 1] += ' ' + line.trim();
    else paragraph.push(line.trim());
  }
  flush();
  return <div className="release-notes">{blocks}</div>;
}

const formatDate = (date: string) => new Date(date + 'T00:00:00').toLocaleDateString(undefined, { dateStyle: 'medium' });

export function ChangeLog() {
  const [open, setOpen] = useState(false);
  const [data, setData] = useState<ChangeLogData | null>(null);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!open || data) return;
    let current = true;
    setFailed(false);
    fetch('./change-log.json')
      .then(response => { if (!response.ok) throw new Error(`Status ${response.status}`); return response.json(); })
      .then(value => { if (current) setData(value); })
      .catch(() => { if (current) setFailed(true); });
    return () => { current = false; };
  }, [open, data]);
  return <>
    <Button onClick={() => setOpen(true)}><Icon name="list" size={17} />Change Log</Button>
    <Modal open={open} onClose={() => setOpen(false)} title="Change Log" description="What changed in each Studio release." wide
      footer={<Button onClick={() => setOpen(false)}>Close</Button>}>
      {!data && <StatusText live tone={failed ? 'warning' : 'muted'}>{failed ? 'Could not open the Change Log. Close this window and try again.' : 'Opening the Change Log…'}</StatusText>}
      {!!data?.unreleased.length && <Disclosure title="Not released yet" meta="In this local build" defaultOpen>
        <div className="release-notes">
          <p>Commits since {data.version}. Uncommitted edits are not listed.</p>
          <ul>{data.unreleased.map((change, i) => <li key={i}>{change.text}</li>)}</ul>
        </div>
      </Disclosure>}
      {data?.releases.map((release, i) => <Disclosure key={release.version} title={release.version}
        meta={(release.version === data.version ? 'Installed · ' : '') + formatDate(release.date)}
        defaultOpen={i === 0 && !data.unreleased.length}>
        <ReleaseNotes text={release.notes} />
      </Disclosure>)}
    </Modal>
  </>;
}

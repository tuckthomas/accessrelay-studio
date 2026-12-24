import { useEffect, useState, type ReactNode } from 'react';
import { Button, Disclosure, Icon, KeyValueList, Modal, Notice, StatusText, type PageProps } from '../../ui';

type ChangeLogData = {
  version: string;
  local: boolean;
  build: { commit: string; date: string; edited: boolean } | null;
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

type MainComparison = { state: 'checking' | 'current' | 'behind' | 'unknown'; missing: string[] };

/** A local build contains whatever its source folder held. Say which commit that was and what GitHub has beyond it. */
function LocalBuild({ data, main, retry }: { data: ChangeLogData; main: MainComparison; retry: () => void }) {
  const count = main.missing.length;
  return <>
    <KeyValueList items={[
      { label: 'This build', value: 'Local build' },
      { label: 'Built from commit', value: data.build?.commit.slice(0, 9) ?? 'Unknown', mono: true },
      ...(data.build ? [{ label: 'Commit date', value: new Date(data.build.date).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) }] : []),
      ...(data.build?.edited ? [{ label: 'Other changes', value: 'Includes edits that were not committed' }] : []),
    ]} />
    {main.state === 'checking' && <StatusText live>Checking GitHub for newer changes…</StatusText>}
    {main.state === 'current' && <StatusText live tone="success">This build has every app change on GitHub’s main branch.</StatusText>}
    {main.state === 'unknown' && <Notice tone="warning" title="Could not check GitHub"><div className="stack-sm">
      <p>This build may be out of date.</p><div><Button onClick={retry}>Check again</Button></div></div></Notice>}
    {main.state === 'behind' && <>
      <Notice tone="warning" title="This build is out of date">
        GitHub has {count} newer {count === 1 ? 'change' : 'changes'}. Get the latest source, then update Studio.
      </Notice>
      <Disclosure title="Missing from this build" meta={`${count} on GitHub`} defaultOpen>
        <div className="release-notes"><ul>{main.missing.map((text, i) => <li key={i}>{text}</li>)}</ul></div>
      </Disclosure>
    </>}
  </>;
}

export function ChangeLog({ command }: Pick<PageProps, 'command'>) {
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
  const local = !!data?.local;
  const [main, setMain] = useState<MainComparison>({ state: 'checking', missing: [] });
  const [attempt, setAttempt] = useState(0);
  // Check each time the window opens. An earlier answer may be out of date.
  useEffect(() => {
    if (!open || !local) return;
    let current = true;
    setMain({ state: 'checking', missing: [] });
    command('compareWithMain')
      .then(value => { if (current) setMain(value?.state ? value : { state: 'unknown', missing: [] }); })
      .catch(() => { if (current) setMain({ state: 'unknown', missing: [] }); });
    return () => { current = false; };
    // The page passes a new command function on some renders. That must not start another check.
  }, [open, local, attempt]);
  return <>
    <Button onClick={() => setOpen(true)}><Icon name="list" size={17} />Change Log</Button>
    <Modal open={open} onClose={() => setOpen(false)} title="Change Log" description="What changed in each Studio release." wide
      footer={<Button onClick={() => setOpen(false)}>Close</Button>}>
      {!data && <StatusText live tone={failed ? 'warning' : 'muted'}>{failed ? 'Could not open the Change Log. Close this window and try again.' : 'Opening the Change Log…'}</StatusText>}
      {local && <LocalBuild data={data!} main={main} retry={() => setAttempt(value => value + 1)} />}
      {!!data?.unreleased.length && <Disclosure title="In this build, not released yet" meta={`${data.unreleased.length} since ${data.version}`} defaultOpen>
        <div className="release-notes">
          <p>These are commit titles, newest first. A later change can replace an earlier one.</p>
          <ul>{data.unreleased.map((change, i) => <li key={i}>{change.text}</li>)}</ul>
        </div>
      </Disclosure>}
      {data?.releases.map((release, i) => <Disclosure key={release.version} title={release.version}
        meta={(release.version === data.version && !data.unreleased.length ? 'Installed · ' : '') + formatDate(release.date)}
        defaultOpen={i === 0 && !data.unreleased.length}>
        <ReleaseNotes text={release.notes} />
      </Disclosure>)}
    </Modal>
  </>;
}

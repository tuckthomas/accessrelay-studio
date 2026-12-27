import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { GameCover } from '../components/GameCover';
import { Button, Card, Checkbox, ConfirmDialog, EmptyState, Field, Icon, Input, Modal, Notice, SectionHeader, StatusText, Tabs } from '../ui';

type Game = {
  id: string;
  name: string;
  imageUrl?: string | null;
  installed?: boolean | null;
  canStart: boolean;
};
type PcGame = { id: string; name: string; store?: string | null; program?: string | null; imageUrl?: string | null; iconUrl?: string | null };
type PcLibrary = { folders: { path: string; available: boolean; games: number }[]; games: PcGame[] };
const errorText = (reason: unknown) => reason instanceof Error ? reason.message : String(reason);
type Library = { signedIn: boolean; installedKnown?: boolean; games?: Game[] };
export type LibrarySnapshot = { xbox?: Library | null; pc?: PcLibrary | null };

function outcome(game: Game, result?: string): { tone: 'success' | 'warning' | 'info'; text: string } | null {
  const manual = `The player is open. Start ${game.name} on your Xbox.`;
  switch (result) {
    case 'started': return { tone: 'success', text: `${game.name} is running.` };
    case 'playerOnly': return { tone: 'info', text: `Studio cannot start this game for you. ${manual}` };
    case 'unconfirmed': return { tone: 'warning', text: `Your Xbox accepted the request, but the game has not appeared yet. If it does not open, start ${game.name} on your Xbox.` };
    case 'remoteOff': return { tone: 'warning', text: `Remote features are turned off on your Xbox, so Studio could not start the game. ${manual}` };
    case 'refused': return { tone: 'warning', text: `Your Xbox did not start the game. ${manual}` };
    case 'stopped': return { tone: 'info', text: 'The player closed before the game started.' };
    default: return null;
  }
}

function GameCard({ name, platform, imageUrl, iconUrl, children }: {
  name: string; platform: 'xbox' | 'pc'; imageUrl?: string | null; iconUrl?: string | null; children: ReactNode;
}) {
  const label = platform === 'xbox' ? 'Xbox' : 'PC';
  return <Card className="library-card">
    <div className="library-card-cover">
      <GameCover imageUrl={imageUrl} iconUrl={iconUrl} />
      <span className="library-platform" role="img" aria-label={label} title={label}><Icon name={platform === 'xbox' ? 'xbox' : 'windows'} size={22} /></span>
    </div>
    <div className="library-card-body">
      <h2 title={name}>{name}</h2>
      <div className="library-card-action">{children}</div>
    </div>
  </Card>;
}

export function LibraryPage({ command, pcCommand, openCapture, initial }: {
  initial?: LibrarySnapshot | null;
  command: (action: string, args?: any) => Promise<any>;
  pcCommand: (action: string, args?: any) => Promise<any>;
  openCapture: () => void;
}) {
  // Only the page-entry snapshot carries the lists. Later status updates must
  // neither trigger another request nor replace a manual refresh.
  const [ready] = useState(() => ({ xbox: !!initial?.xbox, pc: !!initial?.pc }));
  const [library, setLibrary] = useState<Library | null>(initial?.xbox ?? null);
  const [loading, setLoading] = useState(!ready.xbox);
  const [error, setError] = useState('');
  const [platform, setPlatform] = useState('all');
  const [installedOnly, setInstalledOnly] = useState(true);
  const [query, setQuery] = useState('');
  const [starting, setStarting] = useState('');
  const [message, setMessage] = useState<ReturnType<typeof outcome>>(null);
  const [replacing, setReplacing] = useState<{ game: Game; running: string } | null>(null);
  const request = useRef(0);
  const [pc, setPc] = useState<PcLibrary | null>(initial?.pc ?? null);
  const [pcBusy, setPcBusy] = useState('');
  const [pcError, setPcError] = useState('');
  const [foldersOpen, setFoldersOpen] = useState(false);

  const load = useCallback(async (refresh: boolean) => {
    const current = ++request.current;
    setLoading(true);
    setError('');
    try {
      const result = await command('libraryLoad', { refresh });
      if (current === request.current) setLibrary(result ?? { signedIn: false });
    } catch (reason) {
      if (current === request.current) setError(errorText(reason));
    } finally { if (current === request.current) setLoading(false); }
  }, [command]);
  useEffect(() => {
    if (!ready.xbox) void load(false);
    return () => { request.current++; };
  }, [load, ready.xbox]);

  const changePc = useCallback(async (action: string, args?: any) => {
    setPcBusy(action);
    setPcError('');
    try {
      const result = await pcCommand(action, args);
      if (result) setPc(result);
    } catch (reason) { setPcError(errorText(reason)); }
    finally { setPcBusy(''); }
  }, [pcCommand]);
  useEffect(() => {
    if (!ready.pc) void changePc('load', { refresh: false });
  }, [changePc, ready.pc]);

  async function playPc(game: PcGame) {
    setStarting(game.id);
    setMessage(null);
    setPcError('');
    try {
      await pcCommand('play', { id: game.id });
      setMessage({ tone: 'info', text: `${game.store ?? 'Windows'} is starting ${game.name}. To use Studio with it, choose its window in Capture.` });
    } catch (reason) { setPcError(errorText(reason)); }
    finally { setStarting(''); }
  }

  async function play(game: Game, replace = false) {
    setStarting(game.id);
    setMessage(null);
    setError('');
    try {
      const result = await command('libraryPlay', { id: game.id, replace });
      if (result?.result === 'confirm') setReplacing({ game, running: result.running });
      else setMessage(outcome(game, result?.result));
    } catch (reason) { setError(errorText(reason)); }
    finally { setStarting(''); }
  }

  const games = library?.games ?? [];
  const pcGames = pc?.games ?? [];
  const known = library?.installedKnown === true;
  const showXbox = platform !== 'pc', showPc = platform !== 'xbox';
  const search = query.trim().toLocaleLowerCase();
  const matches = (game: { name: string }) => game.name.toLocaleLowerCase().includes(search);
  const xboxListed = known && installedOnly ? games.filter(game => game.installed) : games;
  const xboxShown = showXbox ? xboxListed.filter(matches) : [];
  const pcShown = showPc ? pcGames.filter(matches) : [];
  const startingGame = games.find(game => game.id === starting);
  const signedOut = library?.signedIn === false;
  const hasGames = showXbox && games.length > 0 || showPc && pcGames.length > 0;
  const waiting = showXbox && !library && loading || showPc && !pc && !!pcBusy;
  const refreshing = loading || pcBusy === 'load';
  const signIn = <Button onClick={openCapture}>Sign in to Xbox</Button>;
  const chooseFolders = <Button onClick={() => setFoldersOpen(true)}><Icon name="folder" size={17} />Game folders</Button>;

  return <div className="page-stack">
    <SectionHeader title="Library"
      description="Xbox console games you have played or installed, and PC games from folders you add."
      actions={<>
        {chooseFolders}
        <Button busy={refreshing} disabled={!!starting || !!pcBusy} onClick={() => { void load(true); void changePc('load', { refresh: true }); }}>
          {!refreshing && <Icon name="refresh" size={17} />}Refresh
        </Button>
      </>} />

    {error && <Notice tone="danger">{error}</Notice>}
    {pcError && !foldersOpen && <Notice tone="danger">{pcError}</Notice>}
    {message && <Notice tone={message.tone}>{message.text}</Notice>}
    {startingGame && <StatusText live>Opening the player and starting {startingGame.name}…</StatusText>}

    <Tabs ariaLabel="Platform" value={platform} onChange={setPlatform} items={[
      { id: 'all', label: 'All', icon: 'library', count: xboxListed.length + pcGames.length },
      { id: 'xbox', label: 'Xbox', icon: 'xbox', count: xboxListed.length },
      { id: 'pc', label: 'PC', icon: 'windows', count: pcGames.length }
    ]} />

    {waiting && <StatusText live>{showXbox && !library && loading ? 'Loading your Xbox games…' : 'Looking for PC games…'}</StatusText>}
    {hasGames ? <>
      {showXbox && library?.signedIn && !known && <Notice>Studio could not check which Xbox games are installed, so it cannot start them for you. You can still open the player.</Notice>}
      <Field label="Search">
        <Input type="search" placeholder="Search your library" value={query} onChange={event => setQuery(event.target.value)} />
      </Field>
      {showXbox && known && <label className="check-row">
        <Checkbox checked={installedOnly} onChange={event => setInstalledOnly(event.target.checked)} />
        Hide Xbox games that are not installed
      </label>}
      {showXbox && signedOut && <div className="row"><span className="subtle">Sign in to see your Xbox games too.</span>{signIn}</div>}
      {xboxShown.length + pcShown.length === 0
        ? <StatusText live>{search ? 'No games match your search.' : 'No installed games were found on your Xbox.'}</StatusText>
        : <section className="library-grid" aria-label="Games">
          {xboxShown.map(game => <GameCard key={game.id} name={game.name} platform="xbox" imageUrl={game.imageUrl}>
            {game.installed === false ? <p className="subtle">Not installed</p>
              : <Button variant="primary" busy={starting === game.id} disabled={!!starting}
                aria-label={(game.canStart ? 'Play ' : 'Open player for ') + game.name} onClick={() => void play(game)}>
                {starting !== game.id && <Icon name={game.canStart ? 'play' : 'player'} size={17} />}{game.canStart ? 'Play' : 'Open player'}
              </Button>}
          </GameCard>)}
          {pcShown.map(game => <GameCard key={game.id} name={game.name} platform="pc" imageUrl={game.imageUrl} iconUrl={game.iconUrl}>
            <Button variant="primary" busy={starting === game.id} disabled={!!starting} aria-label={`Play ${game.name} on this PC`}
              title={game.store ?? (game.program ? `Starts ${game.program}` : undefined)}
              onClick={() => void playPc(game)}>{starting !== game.id && <Icon name="play" size={17} />}Play</Button>
          </GameCard>)}
        </section>}
    </> : waiting ? null
      : platform === 'pc' ? <EmptyState headingLevel={2} icon="folder" title={pc?.folders.length ? 'No PC games found' : 'Add your PC games'}
        description={pc?.folders.length ? 'Studio found no games in your folders. Add the folder that holds your games, such as a Steam library.'
          : 'Choose one or more folders, such as a Steam library, and Studio will look for games in them.'} action={chooseFolders} />
      : signedOut ? <EmptyState headingLevel={2} icon="library" title="Add games to your library"
        description={platform === 'xbox' ? 'Sign in to Xbox Remote Play in Capture, then return to your library.'
          : 'Sign in to Xbox to see your console games, or add folders that hold your PC games.'}
        action={<div className="row">{signIn}{platform === 'all' && chooseFolders}</div>} />
      : library ? <EmptyState headingLevel={2} icon="library" title="No games found" description="Xbox returned no console games for this account." />
      : <div className="row"><Button variant="primary" onClick={() => void load(true)}>Try again</Button></div>}

    <Modal open={foldersOpen} title="Game folders" onClose={() => setFoldersOpen(false)}
      description="Studio looks for PC games in these folders. Removing a folder here does not delete anything from your PC."
      footer={<>
        <Button onClick={() => setFoldersOpen(false)}>Done</Button>
        <Button variant="primary" busy={pcBusy === 'folderAdd'} disabled={!!pcBusy} onClick={() => void changePc('folderAdd')}>
          {pcBusy !== 'folderAdd' && <Icon name="plus" size={17} />}Add folder
        </Button>
      </>}>
      {pcError && <Notice tone="danger">{pcError}</Notice>}
      {pc?.folders.length ? pc.folders.map(folder => <div key={folder.path} className="library-folder">
        <div><strong>{folder.path}</strong>
          <p className="subtle">{!folder.available ? 'Folder not found. Check that its drive is connected.' : folder.games === 1 ? '1 game' : `${folder.games} games`}</p></div>
        <Button variant="danger" disabled={!!pcBusy} aria-label={`Remove ${folder.path}`} onClick={() => void changePc('folderRemove', { path: folder.path })}>Remove</Button>
      </div>) : <p className="subtle">No folders added yet.</p>}
    </Modal>
    <ConfirmDialog open={replacing !== null} title={`Start ${replacing?.game.name ?? 'this game'}?`} confirmLabel="Start game"
      description={`${replacing?.running ?? 'Another game'} is running on your Xbox. Starting another game may close it, so save your progress first.`}
      onClose={() => setReplacing(null)}
      onConfirm={() => { if (replacing) void play(replacing.game, true); }} />
  </div>;
}

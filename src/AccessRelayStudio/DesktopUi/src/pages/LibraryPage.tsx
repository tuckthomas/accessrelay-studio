import { useCallback, useEffect, useRef, useState } from 'react';
import { Badge, Button, Card, ConfirmDialog, EmptyState, Field, Icon, Input, Notice, SectionHeader, StatusText, Tabs } from '../ui';

type Game = {
  id: string;
  name: string;
  imageUrl?: string | null;
  lastPlayed?: string | null;
  installed?: boolean | null;
  canStart: boolean;
  pluginName?: string | null;
};
type Library = { signedIn: boolean; installedKnown?: boolean; games?: Game[] };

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

function Cover({ game }: { game: Game }) {
  const [failed, setFailed] = useState(false);
  return game.imageUrl && !failed
    ? <img src={game.imageUrl} alt="" loading="lazy" onError={() => setFailed(true)} />
    : <div className="game-cover-fallback"><Icon name="gamepad" size={32} /></div>;
}

export function LibraryPage({ command, openCapture }: {
  command: (action: string, args?: any) => Promise<any>;
  openCapture: () => void;
}) {
  const [library, setLibrary] = useState<Library | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [view, setView] = useState('installed');
  const [query, setQuery] = useState('');
  const [starting, setStarting] = useState('');
  const [message, setMessage] = useState<ReturnType<typeof outcome>>(null);
  const [replacing, setReplacing] = useState<{ game: Game; running: string } | null>(null);
  const request = useRef(0);

  const load = useCallback(async (refresh: boolean) => {
    const current = ++request.current;
    setLoading(true);
    setError('');
    try {
      const result = await command('libraryLoad', { refresh });
      if (current === request.current) setLibrary(result ?? { signedIn: false });
    } catch (reason) {
      if (current === request.current) setError(reason instanceof Error ? reason.message : String(reason));
    } finally { if (current === request.current) setLoading(false); }
  }, [command]);
  useEffect(() => {
    void load(false);
    return () => { request.current++; };
  }, [load]);

  async function play(game: Game, replace = false) {
    setStarting(game.id);
    setMessage(null);
    setError('');
    try {
      const result = await command('libraryPlay', { id: game.id, replace });
      if (result?.result === 'confirm') setReplacing({ game, running: result.running });
      else setMessage(outcome(game, result?.result));
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setStarting(''); }
  }

  const games = library?.games ?? [];
  const known = library?.installedKnown === true;
  const installed = games.filter(game => game.installed);
  const search = query.trim().toLocaleLowerCase();
  const shown = (known && view === 'installed' ? installed : games).filter(game => game.name.toLocaleLowerCase().includes(search));
  const startingGame = games.find(game => game.id === starting);

  return <div className="page-stack">
    <SectionHeader title="Library"
      description="Xbox console games you have played or installed. Games you own but have never played or installed are not listed."
      actions={library?.signedIn && <Button busy={loading} disabled={!!starting} onClick={() => void load(true)}>
        {!loading && <Icon name="refresh" size={17} />}Refresh
      </Button>} />

    {error && <Notice tone="danger">{error}</Notice>}
    {message && <Notice tone={message.tone}>{message.text}</Notice>}
    {startingGame && <StatusText live>Opening the player and starting {startingGame.name}…</StatusText>}

    {!library ? loading ? <StatusText live>Loading your Xbox games…</StatusText>
      : <div className="row"><Button variant="primary" onClick={() => void load(true)}>Try again</Button></div>
      : !library.signedIn ? <EmptyState headingLevel={2} icon="library" title="Sign in to see your games"
        description="Sign in to Xbox Remote Play in Capture, then return to your library."
        action={<Button variant="primary" onClick={openCapture}>Open Capture</Button>} />
      : games.length === 0 ? <EmptyState headingLevel={2} icon="library" title="No games found"
        description="Xbox returned no console games for this account." />
      : <>
        {!known && <Notice>Studio could not check which games are installed, so it cannot start them for you. You can still open the player.</Notice>}
        <Field label="Search">
          <Input type="search" placeholder="Search your library" value={query} onChange={event => setQuery(event.target.value)} />
        </Field>
        {known && <Tabs ariaLabel="Games shown" value={view} onChange={setView} items={[
          { id: 'installed', label: 'Installed', count: installed.length },
          { id: 'all', label: 'All games', count: games.length }
        ]} />}
        {shown.length === 0 ? <StatusText live>{search ? 'No games match your search.' : 'No installed games were found on your Xbox.'}</StatusText>
          : <section className="library-grid" aria-label="Xbox games">
            {shown.map(game => <Card key={game.id} className="library-card">
              <div className="library-card-cover"><Cover game={game} /></div>
              <div className="library-card-body">
                <h2>{game.name}</h2>
                {game.pluginName && <Badge tone="mint">Plugin installed</Badge>}
                {game.lastPlayed && <p className="subtle">Played {new Date(game.lastPlayed).toLocaleDateString()}</p>}
                <div className="library-card-action">
                  {game.installed === false ? <p className="subtle">Not installed</p>
                    : <Button variant="primary" busy={starting === game.id} disabled={!!starting}
                      aria-label={(game.canStart ? 'Play ' : 'Open player for ') + game.name} onClick={() => void play(game)}>
                      {starting !== game.id && <Icon name={game.canStart ? 'play' : 'player'} size={17} />}{game.canStart ? 'Play' : 'Open player'}
                    </Button>}
                </div>
              </div>
            </Card>)}
          </section>}
      </>}

    <ConfirmDialog open={replacing !== null} title={`Start ${replacing?.game.name ?? 'this game'}?`} confirmLabel="Start game"
      description={`${replacing?.running ?? 'Another game'} is running on your Xbox. Starting another game may close it, so save your progress first.`}
      onClose={() => setReplacing(null)}
      onConfirm={() => { if (replacing) void play(replacing.game, true); }} />
  </div>;
}

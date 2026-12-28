import type { GameUiDescriptor } from './game-plugins/api';

export type GameCardDescriptor = Pick<GameUiDescriptor, 'id' | 'gameName' | 'coverUrl'>
  & Partial<Pick<GameUiDescriptor, 'packageId' | 'version'>>;

export function gameCardTitle(name: string, gameName?: string): string {
  const game = gameName?.trim();
  if (!game || name.toLowerCase().includes(game.toLowerCase())) return name;
  return `${game} — ${name}`;
}

// Packages sharing an ID have individual subheadings under the game title.
export function gameGroupTitle(entries: { name: string; gameName?: string }[], fallback: string, installedGame?: string) {
  const game = entries.find(entry => entry.gameName)?.gameName || installedGame;
  if (!game) return fallback;
  return entries.length === 1 ? gameCardTitle(entries[0].name, game) : game;
}

export type GameMeta = {
  id: string;
  title: string;
};

export function getGameMeta(gameId: string, preferredTitle?: string): GameMeta {
  const cleaned = (preferredTitle || '').trim();
  const label = cleaned || gameId
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map(part => {
      const match = /^([a-z]+)(\d[a-z0-9]*)$/i.exec(part);
      if (match) return `${match[1].toUpperCase()} ${match[2].toUpperCase()}`;
      return part.charAt(0).toUpperCase() + part.slice(1);
    })
    .join(' ');
  return {
    id: gameId,
    title: label || 'Game add-on',
  };
}

import { useState } from 'react';
import { Icon } from '../ui';

export function GameCover({ imageUrl, iconUrl, title }: {
  imageUrl?: string | null;
  iconUrl?: string | null;
  title?: string;
}) {
  const [failedUrl, setFailedUrl] = useState<string>();
  if (imageUrl && imageUrl !== failedUrl) {
    return <img src={imageUrl} alt={title ? `${title} cover art` : ''} loading="lazy" onError={() => setFailedUrl(imageUrl)} />;
  }
  if (iconUrl) return <img className="library-card-icon" src={iconUrl} alt="" />;
  return <div className="game-cover-fallback">{!title && <Icon name="gamepad" size={32} />}</div>;
}

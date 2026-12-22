import { useCallback, useEffect, useState } from 'react';
import { desktop } from './api';
import { ActionMenu, ActionMenuItem, ConfirmDialog, Icon } from './ui';

export type XboxAccount = { signedIn: boolean; gamertag?: string | null; gamerscore?: string | null; imageUrl?: string | null };

/** Rereads the account when Remote Play reports a sign-in or sign-out. */
export function useXboxAccount(ready: boolean, signedIn?: boolean): [XboxAccount | null, () => void] {
  const [account, setAccount] = useState<XboxAccount | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!ready) return;
    let current = true;
    desktop.command('vision.accountLoad')
      .then(result => { if (current) setAccount(result ?? { signedIn: false }); })
      .catch(() => { if (current) setAccount({ signedIn: signedIn === true }); });
    return () => { current = false; };
  }, [ready, signedIn, attempt]);
  return [account, useCallback(() => setAttempt(value => value + 1), [])];
}

export function ProfileMenu({ account, openProfile, openLibrary, openConnection, signOut }: {
  account: XboxAccount | null;
  openProfile: () => void;
  openLibrary: () => void;
  openConnection: () => void;
  signOut: () => Promise<void>;
}) {
  const [failedImage, setFailedImage] = useState('');
  const [confirming, setConfirming] = useState(false);
  const signedIn = account?.signedIn === true;
  const name = account?.gamertag || 'Xbox account';
  const image = signedIn && account?.imageUrl && account.imageUrl !== failedImage ? account.imageUrl : '';
  return <>
    <ActionMenu label={signedIn ? (account?.gamertag ? `Xbox account: ${account.gamertag}` : 'Xbox account') : 'Xbox account: signed out'}
      triggerClassName="profile-trigger"
      trigger={image ? <img src={image} alt="" onError={() => setFailedImage(image)} /> : <Icon name="user" size={20} />}
      heading={signedIn ? <><strong>{name}</strong>{account?.gamerscore && <span>Gamerscore {Number(account.gamerscore).toLocaleString()}</span>}</> : undefined}>
      {signedIn ? <>
        <ActionMenuItem onSelect={openProfile}><Icon name="user" size={17} />View Xbox profile</ActionMenuItem>
        <ActionMenuItem onSelect={openLibrary}><Icon name="library" size={17} />Library</ActionMenuItem>
        <ActionMenuItem onSelect={openConnection}><Icon name="player" size={17} />Xbox connection</ActionMenuItem>
        <ActionMenuItem onSelect={() => setConfirming(true)}><Icon name="power" size={17} />Sign out</ActionMenuItem>
      </> : <ActionMenuItem onSelect={openConnection}><Icon name="user" size={17} />Sign in to Xbox</ActionMenuItem>}
    </ActionMenu>
    <ConfirmDialog open={confirming} title="Sign out of Xbox?" confirmLabel="Sign out"
      description="This closes the Xbox player if it is open. You will need to sign in again to use Remote Play and your library."
      onClose={() => setConfirming(false)} onConfirm={signOut} />
  </>;
}

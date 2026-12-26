import React from 'react';
import ReactDOM from 'react-dom/client';
import { App } from './App';
import { workspaceModule } from './WorkspaceModule';
import { followOtherWindows, initializeTheme } from './theme';
import { installButtonSounds } from './buttonSounds';
import './styles.css';

// A file dropped outside a drop area does nothing, instead of opening in place of Studio.
for (const type of ['dragover', 'drop'] as const) window.addEventListener(type, event => {
  if (event.defaultPrevented || !event.dataTransfer?.types.includes('Files')) return;
  event.preventDefault(); event.dataTransfer.dropEffect = 'none';
});
installButtonSounds();
initializeTheme();
followOtherWindows();
const surfaceParam = new URLSearchParams(location.search).get('surface');
const detached = surfaceParam === 'gameplay';
const gallery = import.meta.env.DEV && surfaceParam === 'gallery';
if (detached) document.documentElement.dataset.surface = 'gameplay';
const Surface = detached
  ? workspaceModule(() => import('./DetachedGameplayView').then(module => module.DetachedGameplayView))
  : gallery
    ? workspaceModule(() => import('./DesignGallery').then(module => module.DesignGallery))
    : App;
ReactDOM.createRoot(document.getElementById('root')!).render(<React.StrictMode><Surface /></React.StrictMode>);

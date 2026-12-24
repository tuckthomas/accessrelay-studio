import React from 'react';
import ReactDOM from 'react-dom/client';
import { App } from './App';
import { workspaceModule } from './WorkspaceModule';
import { followOtherWindows, initializeTheme } from './theme';
import './styles.css';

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

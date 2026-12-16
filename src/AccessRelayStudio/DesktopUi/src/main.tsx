import React from 'react';
import ReactDOM from 'react-dom/client';
import { App } from './App';
import { workspaceModule } from './WorkspaceModule';
import { initializeTheme } from './theme';
import './styles.css';

initializeTheme();
const detached = new URLSearchParams(location.search).get('surface') === 'gameplay';
if (detached) document.documentElement.dataset.surface = 'gameplay';
const Surface = detached ? workspaceModule(() => import('./DetachedGameplayView').then(module => module.DetachedGameplayView)) : App;
ReactDOM.createRoot(document.getElementById('root')!).render(<React.StrictMode><Surface /></React.StrictMode>);

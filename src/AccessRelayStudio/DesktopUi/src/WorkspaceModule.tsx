import { Component, lazy, Suspense, type ComponentType, type ReactNode } from 'react';
import { desktop } from './api';
import { Button, Notice } from './ui';

// Keep the shell, switch scanner and emergency controls mounted when an editor cannot load.
class Recovery extends Component<{ retry: () => void; children: ReactNode }, { failed: boolean; stopped: string }> {
  state = { failed: false, stopped: '' };
  static getDerivedStateFromError() { return { failed: true }; }
  private stopAll = async () => {
    window.dispatchEvent(new Event('accessrelay-stop-all'));
    try {
      const result = await desktop.command('app.stopAll');
      this.setState({ stopped: result?.message || 'Processing stopped.' });
    } catch (error) {
      this.setState({ stopped: error instanceof Error ? error.message : String(error) });
    }
  };
  render() {
    if (!this.state.failed) return this.props.children;
    return <Notice tone="danger">
      <p>This workspace could not open. Check the local installation.</p>
      <div className="row">
        <Button variant="primary" onClick={this.props.retry}>Try opening this workspace again</Button>
        <Button variant="danger" aria-keyshortcuts="F9" onClick={() => void this.stopAll()}>Stop all</Button>
      </div>
      {this.state.stopped && <span role="status">{this.state.stopped}</span>}
    </Notice>;
  }
}

export function workspaceModule<P extends object>(load: (() => Promise<ComponentType<P>>) | { default: ComponentType<P> }) {
  const create = () => typeof load === 'function' ? lazy(async () => ({ default: await load() })) : load.default;
  const first = create();
  return class WorkspaceModule extends Component<P, { attempt: number; page: typeof first }> {
    state = { attempt: 0, page: first };
    retry = () => {
      this.setState(({ attempt }) => ({ attempt: attempt + 1, page: create() }));
    };
    render() {
      const Content = this.state.page as ComponentType<P>;
      return <Recovery key={this.state.attempt} retry={this.retry}>
        <Suspense fallback={<p role="status">Opening workspace…</p>}>
          <Content {...this.props} />
        </Suspense>
      </Recovery>;
    }
  };
}

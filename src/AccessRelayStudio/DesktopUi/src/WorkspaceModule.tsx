import { Component, lazy, Suspense, type ComponentType, type ReactNode } from 'react';
import { Button, Notice } from './ui';

// Keep the shell, switch scanner and emergency controls mounted when an editor cannot load.
class Recovery extends Component<{ retry: () => void; children: ReactNode }, { failed: boolean }> {
  state = { failed: false };
  static getDerivedStateFromError() { return { failed: true }; }
  render() {
    if (!this.state.failed) return this.props.children;
    return <Notice tone="danger">This workspace could not open. Check the local installation.
      <Button onClick={this.props.retry}>Try opening this workspace again</Button>
    </Notice>;
  }
}

export function workspaceModule<P extends object>(load: () => Promise<ComponentType<P>>) {
  const create = () => lazy(async () => ({ default: await load() }));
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

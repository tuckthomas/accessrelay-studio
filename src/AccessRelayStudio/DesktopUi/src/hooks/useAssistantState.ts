import { useEffect, useState } from 'react';

export function useAssistantState(initial: any, command: (action: string, args?: any) => Promise<any>) {
  const [panel, setPanel] = useState(initial);
  useEffect(() => { if (initial) setPanel(initial); }, [initial]);
  useEffect(() => {
    let active = true;
    const refresh = () => {
      void command('assistantState').then(value => { if (active) setPanel(value); }).catch(() => {});
    };
    const timer = window.setInterval(refresh, 3000);
    return () => { active = false; window.clearInterval(timer); };
  }, [command]);
  return [panel, setPanel] as const;
}

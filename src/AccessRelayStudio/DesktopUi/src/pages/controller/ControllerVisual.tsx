import { useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { isDesignPreview } from '../../api';
import { currentCustomTheme, currentTheme, themeChanged } from '../../theme';
import { Button, Card, Select, SelectOption } from '../../ui';

const lower = (value: string) => value ? value[0].toLowerCase() + value.slice(1) : '';
const upper = (value: string) => value ? value[0].toUpperCase() + value.slice(1) : '';

const suggestedModel = (state: any, status: any) => {
  const devices = status.devices || state.devices || [];
  const id = status.selectedDeviceId || state.selectedDeviceId;
  const device = devices.find((item: any) => item.id === id);
  const name = String(device?.name || status.deviceName || '').toLowerCase();
  if (device?.isElite || name.includes('elite')) return 'elite-series-2';
  if (name.includes('dualsense') || device?.productId === 0x0ce6 || device?.productId === 0x0df2) return 'dualsense';
  if (name.includes('dualshock') || device?.vendorId === 0x054c) return 'dualshock-4';
  if (name.includes('switch') || device?.vendorId === 0x057e) return 'switch-pro';
  return device ? 'xbox-one' : 'elite-series-2';
};

const scene = 'https://scene.accessrelay.test';
const bothSidesWidth = 900;
type View = 'front' | 'rear' | 'both';
const sideOf = (control: string): View => /^(small|large)/.test(control) ? 'rear' : 'front';

export function ControllerVisual({ state, status, selected, actions, onSelect, tools }: {
  state: any; status: any; selected: string; onSelect: (value: string) => void;
  /** What each remapped control does. Its label on the controller shows this. */
  actions: Record<string, string>;
  tools?: ReactNode;
}) {
  const iframe = useRef<HTMLIFrameElement>(null);
  const stage = useRef<HTMLDivElement>(null);
  const [model, setModel] = useState(() => suggestedModel(state, status));
  const [ready, setReady] = useState(false);
  const [wide, setWide] = useState(false);
  const [chosen, setChosen] = useState<View | null>(null);
  const initialTheme = useRef(currentTheme());
  const view = chosen === 'both' && !wide ? sideOf(selected) : chosen ?? (wide ? 'both' : sideOf(selected));
  const send = (payload: object) => iframe.current?.contentWindow?.postMessage({ channel: 'accessrelay-controller', payload }, scene);

  // A side picked by hand gives way when the selected control is on the other one.
  useEffect(() => { setChosen(current => current === null || current === 'both' ? current : sideOf(selected)); }, [selected]);

  useEffect(() => {
    if (!stage.current || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(([entry]) => setWide(entry.contentRect.width >= bothSidesWidth));
    observer.observe(stage.current);
    return () => observer.disconnect();
  }, []);

  useEffect(() => {
    if (!ready) return;
    const syncTheme = () => send({ type: 'theme', theme: currentTheme(), colors: currentCustomTheme()?.colors ?? {} });
    syncTheme();
    window.addEventListener(themeChanged, syncTheme);
    return () => window.removeEventListener(themeChanged, syncTheme);
  }, [ready]);

  const deviceId = status.selectedDeviceId || state.selectedDeviceId;
  useEffect(() => { setReady(false); setModel(suggestedModel(state, status)); }, [deviceId]);

  useEffect(() => {
    const message = (event: MessageEvent) => {
      if (event.origin !== scene || event.source !== iframe.current?.contentWindow || event.data?.channel !== 'accessrelay-controller') return;
      if (event.data.payload?.type === 'ready') setReady(true);
      if (event.data.payload?.type === 'select') onSelect(lower(event.data.payload.control || ''));
    };
    window.addEventListener('message', message);
    return () => window.removeEventListener('message', message);
  }, [onSelect]);

  useEffect(() => { if (ready) send({ type: 'layout', layout: view }); }, [ready, view]);

  const labels = JSON.stringify(Object.fromEntries(Object.entries(actions).map(([control, text]) => [upper(control), text])));
  useEffect(() => { if (ready) send({ type: 'bindings', bindings: JSON.parse(labels) }); }, [ready, labels]);

  useEffect(() => {
    if (!ready) return;
    let assigned = 0;
    for (const control of Object.keys(actions)) {
      assigned |= Number(state.controls?.find((item: any) => item.id === control)?.mask || 0);
    }
    send({
      type: 'state',
      ...(status.input || {}),
      controls: Number(status.visibleControls || status.input?.buttons || 0),
      selected: upper(selected),
      assigned,
      connected: !!status.connected,
    });
  }, [ready, status, selected, state.controls, labels]);

  return <Card className="controller-visual">
    <div className="controller-toolbar">
      {!isDesignPreview && <>
        <div className="view-switch" role="group" aria-label="Side of the controller">
          <Button aria-pressed={view === 'front'} onClick={() => setChosen('front')}>Front</Button>
          <Button aria-pressed={view === 'rear'} onClick={() => setChosen('rear')}>Back</Button>
          {wide && <Button aria-pressed={view === 'both'} onClick={() => setChosen('both')}>Both</Button>}
        </div>
        <Button variant="ghost" title="Drag the controller to turn it" onClick={() => send({ type: 'reset' })}>Reset view</Button>
      </>}
      <div className="controller-tools">
        {tools}
        <Select className="model-select" aria-label="Controller model" value={model} onValueChange={selectionValue => { setReady(false); setModel(selectionValue); }}>
          <SelectOption value="elite-series-2">Elite Series 2</SelectOption>
          <SelectOption value="xbox-one">Xbox One</SelectOption>
          <SelectOption value="dualsense">DualSense</SelectOption>
          <SelectOption value="dualshock-4">DualShock 4</SelectOption>
          <SelectOption value="switch-pro">Switch Pro</SelectOption>
        </Select>
      </div>
    </div>
    <div ref={stage}>
      {isDesignPreview ? (
        <div className="controller-design-preview">
          <svg viewBox="0 0 600 310" role="img" aria-label="Controller design illustration">
            <defs>
              <linearGradient id="controller-body" x1="0" y1="0" x2="0" y2="1">
                <stop offset="0" stopColor="var(--controller-body-top)" />
                <stop offset="1" stopColor="var(--controller-body-bottom)" />
              </linearGradient>
            </defs>
            <ellipse cx="300" cy="272" rx="190" ry="18" fill="var(--controller-shadow)" opacity=".45" />
            <path d="M160 55C122 60 100 113 86 190C74 250 99 278 128 258L192 207H408L472 258C501 278 526 250 514 190C500 113 478 60 440 55C393 43 355 55 300 55S207 43 160 55Z" fill="url(#controller-body)" stroke="var(--controller-shell-stroke)" strokeWidth="3" />
            <path d="M180 58L205 40H263L275 57M325 57L337 40H395L420 58" fill="var(--controller-bumper)" stroke="var(--controller-bumper-stroke)" strokeWidth="4" />
            <circle cx="185" cy="119" r="38" fill="var(--controller-stick-well)" stroke="var(--controller-stick-ring)" strokeWidth="3" />
            <circle cx="185" cy="119" r="24" fill="var(--controller-stick-cap)" stroke="var(--controller-stick-cap-stroke)" strokeWidth="2" />
            <circle cx="350" cy="189" r="34" fill="var(--controller-stick-well)" stroke="var(--controller-stick-ring)" strokeWidth="3" />
            <circle cx="350" cy="189" r="22" fill="var(--controller-stick-cap)" stroke="var(--controller-stick-cap-stroke)" strokeWidth="2" />
            <path d="M228 166V182H211V198H228V215H244V198H261V182H244V166Z" fill="var(--controller-dpad)" stroke="var(--controller-dpad-stroke)" strokeWidth="2" />
            {([
              ['Y', 415, 94, 'var(--controller-btn-y)'],
              ['B', 449, 128, 'var(--controller-btn-b)'],
              ['A', 415, 162, 'var(--controller-btn-a)'],
              ['X', 381, 128, 'var(--controller-btn-x)'],
            ] as const).map(([letter, x, y, fill]) => (
              <g key={letter}>
                <circle cx={x} cy={y} r="16" fill={fill} stroke="var(--controller-btn-stroke)" strokeWidth="3" />
                <text x={x} y={y + 5} textAnchor="middle" fontSize="15" fontFamily="Segoe UI" fill="var(--controller-btn-ink)" fontWeight="600">{letter}</text>
              </g>
            ))}
            <circle cx="300" cy="99" r="14" fill="var(--mint)" />
            <path d="M292 92L308 106M308 92L292 106" stroke="var(--controller-guide-stroke)" strokeWidth="3" />
            <rect x="266" y="132" width="17" height="10" rx="3" fill="var(--controller-menu)" />
            <rect x="317" y="132" width="17" height="10" rx="3" fill="var(--controller-menu)" />
          </svg>
          <span className="subtle">Interactive 3D is available in the installed app.</span>
        </div>
      ) : (
        <iframe
          ref={iframe}
          className="controller-scene"
          key={model}
          src={scene + '/Viewer/index.html?model=' + model + '&theme=' + initialTheme.current}
          title="Interactive 3D controller. Select a control to change what it does. Drag to turn it."
          onLoad={() => setReady(true)}
        />
      )}
    </div>
  </Card>;
}

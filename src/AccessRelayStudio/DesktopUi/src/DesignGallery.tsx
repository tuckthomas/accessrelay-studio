import { useState } from 'react';
import {
  ActionMenu, ActionMenuItem, Badge, Button, Card, Checkbox, DataTable, DirtyFormFooter,
  Disclosure, EmptyState, Field, Icon, Input, KeyValueList, ListRow, MarketplaceCard, MarketplaceDetails, Meter, MetricGrid,
  MetricTile, Modal, NavItem, Notice, OnOffButton, ProfilePicker, SectionHeader, Select, SelectGroup, SelectOption,
  SelectableCard, Slider, StatusText, Tabs, Textarea, Toast, Toggle,
} from './ui';
import { currentTheme, saveTheme, type Theme } from './theme';

export function DesignGallery() {
  const [theme, updateTheme] = useState<Theme>(() => currentTheme());
  const [tab, setTab] = useState('buttons');
  const [selectValue, setSelectValue] = useState('default');
  const [sliderValue, setSliderValue] = useState(65);
  const [toggleOn, setToggleOn] = useState(true);
  const [checked, setChecked] = useState(true);
  const [selectedCard, setSelectedCard] = useState('direct');
  const [selectedRow, setSelectedRow] = useState('profile-1');
  const [profile, setProfile] = useState('default');
  const [dirty, setDirty] = useState(true);
  const [modalOpen, setModalOpen] = useState(false);
  const [toastOpen, setToastOpen] = useState(true);

  const toggleTheme = () => {
    const next: Theme = theme === 'dark' ? 'light' : 'dark';
    saveTheme(next);
    updateTheme(next);
  };

  return <div className="app-shell">
    <aside className="sidebar" aria-label="Gallery navigation">
      <div className="brand">
        <div className="brand-name">AccessRelay<span>Design gallery</span></div>
      </div>
      <nav className="primary-nav" aria-label="Component sections">
        {[
          ['buttons', 'Buttons & states'],
          ['forms', 'Form controls'],
          ['feedback', 'Feedback & data'],
          ['containers', 'Cards & dialogs'],
        ].map(([id, label]) => (
          <NavItem key={id} label={label} icon="sliders" active={tab === id} collapsed={false} onClick={() => setTab(id)} />
        ))}
      </nav>
    </aside>
    <div className="app-content">
      <header className="app-topbar">
        <div className="topbar-breadcrumb"><span>Studio</span><span aria-hidden="true">/</span><strong>Design gallery</strong></div>
        <div className="topbar-actions">
          <Button variant="ghost" className="theme-toggle" onClick={toggleTheme} aria-label={theme === 'dark' ? 'Switch to light mode' : 'Switch to dark mode'}>
            <Icon name={theme === 'dark' ? 'sun' : 'moon'} size={18} />
            <span>{theme === 'dark' ? 'Light mode' : 'Dark mode'}</span>
          </Button>
        </div>
      </header>
      <main className="app-main">
        <div className="content-width page-stack">
          <SectionHeader
            eyebrow="Dev only"
            title="Shared UI component gallery"
            description="Every Studio and game-plugin primitive rendered with live design tokens across light, dark, narrow, and forced-colors modes."
          />

          <Tabs
            ariaLabel="Gallery sections"
            value={tab}
            onChange={setTab}
            items={[
              { id: 'buttons', label: 'Buttons & states' },
              { id: 'forms', label: 'Form controls' },
              { id: 'feedback', label: 'Feedback & data' },
              { id: 'containers', label: 'Cards & dialogs' },
            ]}
          />

          {tab === 'buttons' && <div className="page-stack">
            <Card title="Action variants" description="One visual role per variant. Never use priority colors to imply running state.">
              <div className="row">
                <Button variant="primary">Primary action</Button>
                <Button variant="secondary">Secondary action</Button>
                <Button variant="ghost">Ghost action</Button>
                <Button variant="danger">Danger action</Button>
                <Button variant="dismiss" className="icon-button" aria-label="Dismiss sample"><Icon name="x" size={16} /></Button>
                <Button disabled>Disabled control</Button>
                <Button busy>Busy control</Button>
              </div>
            </Card>

            <Card title="Running state buttons" description="Use the active prop for start/stop and on/off controls: navy Off, green On, muted-blue Disabled.">
              <div className="row">
                <Button active={false}>Start controller</Button>
                <Button active>Stop controller</Button>
                <Button active={false} disabled>Start unavailable</Button>
                <Button active disabled>Stop unavailable</Button>
                <ActionMenu label="Sample actions">
                  <ActionMenuItem onSelect={() => {}}>Rename item</ActionMenuItem>
                  <ActionMenuItem onSelect={() => {}}>Duplicate item</ActionMenuItem>
                  <ActionMenuItem disabled onSelect={() => {}}>Unavailable item</ActionMenuItem>
                </ActionMenu>
              </div>
            </Card>

            <Card title="Badges and inline status" description="Reserve badges for concise status or selection states; use StatusText for calm prose updates.">
              <div className="stack">
                <div className="row">
                  <Badge>Neutral</Badge>
                  <Badge tone="success">Ready</Badge>
                  <Badge tone="warning">Warning</Badge>
                  <Badge tone="danger">Error</Badge>
                  <Badge tone="mint">Active</Badge>
                </div>
                <StatusText tone="muted">Controller disconnected. Connect a controller to start mapping.</StatusText>
                <StatusText tone="success">Saved profile to disk.</StatusText>
                <StatusText tone="danger">Could not reach the selected device.</StatusText>
              </div>
            </Card>
          </div>}

          {tab === 'forms' && <div className="page-stack">
            <Card title="Inputs, selects, sliders, and toggles" description="Every field has a visible label, optional live value readout, and >=14px hint text.">
              <div className="stack">
              <div className="form-grid">
                <Field label="Profile name" hint="Shown in Controller profile menus.">
                  <Input value={profile} onChange={e => setProfile(e.target.value)} />
                </Field>
                <Field label="Capture source" hint="Grouped choices use SelectGroup.">
                  <Select value={selectValue} onValueChange={setSelectValue}>
                    <SelectGroup label="Built-in">
                      <SelectOption value="default">Default source</SelectOption>
                      <SelectOption value="xbox">Direct Xbox Remote Play</SelectOption>
                    </SelectGroup>
                    <SelectGroup label="Windows">
                      <SelectOption value="window">Desktop window capture</SelectOption>
                    </SelectGroup>
                  </Select>
                </Field>
                <Field label="Speech volume" valueText={`${sliderValue}%`} hint="Adjusts local narration level.">
                  <Slider min={0} max={100} value={sliderValue} aria-valuetext={`${sliderValue}%`} onChange={e => setSliderValue(Number(e.target.value))} />
                </Field>
                <Field label="Notes" hint="Optional description for this profile.">
                  <Textarea rows={3} defaultValue="Saved mapping notes." />
                </Field>
              </div>
              <div className="stack">
                <Toggle label="Enable smoothing" description="Applies a gentle filter to stick movement." checked={toggleOn} onChange={setToggleOn} />
                <OnOffButton label="Noise gate" checked={toggleOn} onChange={setToggleOn} />
                <label className="row">
                  <Checkbox checked={checked} onChange={e => setChecked(e.target.checked)} />
                  <span>Remember this choice on next launch</span>
                </label>
              </div>
              </div>
            </Card>

            <Card title="Profile picker and dirty form footer">
              <div className="stack">
                <ProfilePicker
                  label="Controller profile"
                  value={profile}
                  options={[{ id: 'default', name: 'Default' }, { id: 'custom', name: 'Accessibility setup' }]}
                  onSelect={setProfile}
                  onCreate={() => {}}
                />
                <DirtyFormFooter
                  dirty={dirty}
                  saveLabel="Save changes"
                  onSave={() => setDirty(false)}
                  onDiscard={() => setDirty(false)}
                  extraActions={<Button onClick={() => setDirty(true)}>Mark dirty</Button>}
                />
              </div>
            </Card>
          </div>}

          {tab === 'feedback' && <div className="page-stack">
            <Card title="Notices and toasts">
              <div className="stack">
                <Notice announce={false}>Informational notice for inline guidance.</Notice>
                <Notice tone="success" announce={false}>Action completed successfully.</Notice>
                <Notice tone="warning" announce={false}>Check device permissions before continuing.</Notice>
                <Notice tone="danger" announce={false}>Unable to open the selected stream.</Notice>
                {toastOpen && <Toast message="Sample error toast verifying single-line close button alignment on narrow and wide viewports." onDismiss={() => setToastOpen(false)} />}
                {!toastOpen && <Button onClick={() => setToastOpen(true)}>Show sample toast</Button>}
              </div>
            </Card>

            <Card title="Metrics, key-value list, table, and meter">
              <div className="stack">
                <MetricGrid columns={4}>
                  <MetricTile label="Frame rate" value="59.7" unit="FPS" />
                  <MetricTile label="ICE RTT" value="—" />
                  <MetricTile label="Jitter" value="1.8" unit="ms" />
                  <MetricTile label="Packet loss" value="0.0" unit="%" />
                </MetricGrid>
                <Meter label="Output level" value={68} />
                <KeyValueList items={[
                  { label: 'Connection', value: 'Ready' },
                  { label: 'Session ID', value: 'local-preview', mono: true },
                ]} />
                <DataTable
                  caption="Sample measurements"
                  headers={['Metric', 'Value', 'Source']}
                  rows={[
                    { key: 'fps', cells: ['Frame rate', '59.7 FPS', 'Direct Xbox'] },
                    { key: 'decode', cells: ['Decode time', '4.2 ms', 'Hardware'] },
                  ]}
                />
              </div>
            </Card>
          </div>}

          {tab === 'containers' && <div className="page-stack">
            <section className="page-stack" aria-label="Marketplace cards">
            <h2>Marketplace cards</h2>
            <div className="marketplace-grid">
              <MarketplaceCard title="Marketplace card" icon="mic" badge={<Badge tone="success">Installed</Badge>}
                description="Games, add-ons, scripts, controller packs and voice models all use this card."
                meta="Live voice · 327 MB · MIT" source={{ open: () => {} }}
                status={<StatusText tone="success">Needs about 0.7 GB of your 12 GB of video memory.</StatusText>}
                actions={<Button variant="danger"><Icon name="trash" size={17} />Remove</Button>} />
              <MarketplaceCard title="Card with several packages" cover={<div className="game-cover-fallback" />}
                actions={<Button variant="primary"><Icon name="play" size={17} />Open</Button>}>
                <MarketplaceDetails title="First package" description="Each package has its own details." meta="v1.0.0" source={{ open: () => {} }} />
                <MarketplaceDetails title="Second package" description="A line separates them." meta="v1.2.0" source={{ open: () => {} }} />
              </MarketplaceCard>
            </div>
            </section>
            <Card title="Selectable cards, list rows, and disclosure">
              <div className="stack">
                <div className="form-grid" role="radiogroup" aria-label="Sample capture route">
                  <SelectableCard role="radio" selected={selectedCard === 'direct'} onClick={() => setSelectedCard('direct')}>
                    <strong>Direct Xbox</strong>
                    <span className="subtle">Low-latency native stream</span>
                  </SelectableCard>
                  <SelectableCard role="radio" selected={selectedCard === 'window'} onClick={() => setSelectedCard('window')}>
                    <strong>Window capture</strong>
                    <span className="subtle">Reads an open desktop window</span>
                  </SelectableCard>
                </div>
                <div className="stack-sm">
                  <ListRow icon="gamepad" selected={selectedRow === 'profile-1'} onClick={() => setSelectedRow('profile-1')}>Primary controller profile</ListRow>
                  <ListRow icon="gamepad" selected={selectedRow === 'profile-2'} onClick={() => setSelectedRow('profile-2')}>Alternative layout</ListRow>
                </div>
                <Disclosure title="Advanced diagnostics" meta="Collapsed by default">
                  <StatusText>Secondary technical information belongs inside a single-level Disclosure.</StatusText>
                </Disclosure>
              </div>
            </Card>

            <Card title="Empty state and modal" actions={<Button onClick={() => setModalOpen(true)}>Open modal</Button>}>
              <EmptyState title="No scripts yet" description="Create a script or record controller input to get started." action={<Button variant="primary">Create script</Button>} />
            </Card>

            <Modal open={modalOpen} onClose={() => setModalOpen(false)} title="Sample dialog"
              description="Dialogs use the native top layer, trap focus, and return focus on close."
              footer={<><Button onClick={() => setModalOpen(false)}>Cancel</Button><Button variant="primary" onClick={() => setModalOpen(false)}>Done</Button></>}>
              <p>Dialog body content uses the same elevated card surface tokens.</p>
            </Modal>
          </div>}
        </div>
      </main>
    </div>
  </div>;
}

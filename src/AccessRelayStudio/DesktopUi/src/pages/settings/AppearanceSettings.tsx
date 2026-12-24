import { ThemePicture } from '../../components/ThemePicture';
import { chooseTheme, useTheme, type InstalledTheme, type Theme } from '../../theme';
import { Button, Card, Icon, SelectableCard } from '../../ui';

const builtIn: { id: Theme; name: string }[] = [{ id: 'light', name: 'Light' }, { id: 'dark', name: 'Dark' }];

export function AppearanceSettings({ themes = [], openThemes }: { themes?: InstalledTheme[]; openThemes?: () => void }) {
  const { mode, custom } = useTheme();
  const option = (key: string, name: string, selected: boolean, picture: { base: Theme; colors?: Record<string, string> }, choose: () => void) =>
    <SelectableCard key={key} role="radio" selected={selected} className="theme-option" onClick={choose}>
      <ThemePicture {...picture} />
      <span className="theme-option-name">{name}{selected && <Icon name="check" size={17} />}</span>
    </SelectableCard>;
  return <Card title="Appearance" description="Choose a theme. The sun and moon button switches between the last light and dark themes you used.">
    <div className="stack">
      <div className="theme-options" role="radiogroup" aria-label="Theme">
        {builtIn.map(({ id, name }) => option(id, name, !custom && mode === id, { base: id }, () => chooseTheme(id)))}
        {themes.map(theme => option('theme:' + theme.id, theme.name, custom?.id === theme.id, theme, () => chooseTheme(theme)))}
      </div>
      {openThemes && <div className="row"><Button onClick={openThemes}><Icon name="store" size={17} />Find themes in Marketplace</Button></div>}
    </div>
  </Card>;
}

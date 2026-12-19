import { Children, Fragment, isValidElement, useEffect, useRef, useState } from 'react';
import type { ButtonHTMLAttributes, ComponentProps, KeyboardEvent, PointerEvent, ReactNode } from 'react';
import * as Primitive from '@radix-ui/react-select';
import { Check, ChevronDown, ChevronUp } from 'lucide-react';

export function Input({ className = '', ...props }: ComponentProps<'input'>) {
  return <input data-slot="input" className={'ui-input ' + className} {...props} />;
}
export function Slider(props: ComponentProps<'input'>) {
  return <Input {...props} data-slot="slider" type="range" />;
}
export function Checkbox(props: ComponentProps<'input'>) {
  return <Input {...props} data-slot="checkbox" type="checkbox" />;
}
export function Textarea({ className = '', ...props }: ComponentProps<'textarea'>) {
  return <textarea data-slot="textarea" className={'ui-textarea ' + className} {...props} />;
}

type OptionProps = { value?: string | number; children?: ReactNode; disabled?: boolean };
type GroupProps = { label: string; disabled?: boolean; children?: ReactNode };
type ParsedEntry =
  | { kind: 'option'; option: OptionProps }
  | { kind: 'group'; label: string; disabled?: boolean; options: OptionProps[] };

export function SelectOption(_props: OptionProps) { return null; }
export function SelectGroup(_props: GroupProps) { return null; }

function parseEntries(children: ReactNode): ParsedEntry[] {
  const entries: ParsedEntry[] = [];
  Children.forEach(children, child => {
    if (!isValidElement(child)) return;
    if (child.type === Fragment) {
      entries.push(...parseEntries((child.props as { children: ReactNode }).children));
    } else if (child.type === SelectOption) {
      entries.push({ kind: 'option', option: child.props as OptionProps });
    } else if (child.type === SelectGroup || child.type === 'optgroup') {
      const group = child.props as GroupProps;
      const options: OptionProps[] = [];
      for (const nested of parseEntries(group.children)) {
        if (nested.kind === 'option') options.push({ ...nested.option, disabled: group.disabled || nested.option.disabled });
        else options.push(...nested.options.map(option => ({ ...option, disabled: group.disabled || option.disabled })));
      }
      if (options.length) entries.push({ kind: 'group', label: group.label, disabled: group.disabled, options });
    }
  });
  return entries;
}

const flattenOptions = (entries: ParsedEntry[]): OptionProps[] =>
  entries.flatMap(entry => entry.kind === 'option' ? [entry.option] : entry.options);

const textOf = (children: ReactNode): string => Children.toArray(children).map(child => isValidElement(child)
  ? textOf((child.props as { children: ReactNode }).children) : String(child ?? '')).join('');

type SelectProps = Omit<ButtonHTMLAttributes<HTMLButtonElement>, 'value' | 'defaultValue' | 'onChange'> & {
  value?: string | number; defaultValue?: string | number; required?: boolean; onValueChange?: (value: string) => void;
};

// One app-wide Select: keyboard/typeahead, focus return, disabled options, group labels and a
// rounded, collision-aware popup, following the CRM's Radix component pattern.
export function Select({ children, value, defaultValue, onValueChange, disabled, name, required, className = '', title, ...props }: SelectProps) {
  const trigger = useRef<HTMLButtonElement>(null);
  const [container, setContainer] = useState<HTMLElement | undefined>();
  const [boundary, setBoundary] = useState<Element | null>(null);
  const [uncontrolled, setUncontrolled] = useState(defaultValue === undefined ? '' : String(defaultValue));
  const entries = parseEntries(children);
  const options = flattenOptions(entries);
  const selected = value === undefined ? uncontrolled : String(value);
  const selectedOption = options.find(option => String(option.value ?? textOf(option.children)) === selected);
  const scanState = useRef({ options, selected, disabled, onValueChange });
  scanState.current = { options, selected, disabled, onValueChange };
  useEffect(() => {
    const element = trigger.current;
    const adjust = (event: Event) => {
      const direction = (event as CustomEvent<number>).detail, current = scanState.current;
      if (current.disabled || (direction !== 1 && direction !== -1)) return;
      const choices = current.options.filter(option => !option.disabled).map(option => String(option.value ?? textOf(option.children)));
      if (!choices.length) return;
      const index = choices.indexOf(current.selected);
      const next = choices[index < 0 ? direction > 0 ? 0 : choices.length - 1 : (index + direction + choices.length) % choices.length];
      setUncontrolled(next); current.onValueChange?.(next);
    };
    element?.addEventListener('accessrelay-select-adjust', adjust);
    return () => element?.removeEventListener('accessrelay-select-adjust', adjust);
  }, []);
  const encode = (item: string) => 'value:' + item;
  const renderOption = (option: OptionProps, index: number) => {
    const raw = String(option.value ?? textOf(option.children));
    return <Primitive.Item key={String(option.value ?? index)} value={encode(raw)} data-value={raw} disabled={option.disabled} textValue={textOf(option.children)} className="ui-select-item">
      <Primitive.ItemText>{option.children}</Primitive.ItemText>
      <Primitive.ItemIndicator><Check size={16} aria-hidden="true" /></Primitive.ItemIndicator>
    </Primitive.Item>;
  };
  return <Primitive.Root value={selectedOption ? encode(selected) : ''} disabled={disabled || !options.length} name={name} required={required}
    onValueChange={next => { const raw = next.slice(6); setUncontrolled(raw); onValueChange?.(raw); }}
    onOpenChange={open => { if (open) { setContainer(trigger.current?.closest('dialog') ?? undefined); setBoundary(trigger.current?.closest('.modal, .app-main') ?? null); } }}>
    <Primitive.Trigger {...props} ref={trigger} type="button" value={selected} data-scan-choice="" data-slot="select-trigger" className={'ui-select-trigger ' + className}
      title={title ?? textOf(selectedOption?.children)}>
      <Primitive.Value placeholder={textOf(options[0]?.children) || 'Choose an option'} />
      <Primitive.Icon asChild><ChevronDown size={17} aria-hidden="true" /></Primitive.Icon>
    </Primitive.Trigger>
    <Primitive.Portal container={container}><Primitive.Content data-slot="select-content" className="ui-select-content" position="popper"
      align="start" sideOffset={6} collisionPadding={10} collisionBoundary={boundary} avoidCollisions hideWhenDetached>
      <Primitive.ScrollUpButton className="ui-select-scroll"><ChevronUp size={17} aria-hidden="true" /></Primitive.ScrollUpButton>
      <Primitive.Viewport className="ui-select-viewport">{entries.map((entry, index) => entry.kind === 'option'
        ? renderOption(entry.option, index)
        : <Primitive.Group key={'group-' + entry.label + '-' + index}>
            <Primitive.Label className="ui-select-group-label">{entry.label}</Primitive.Label>
            {entry.options.map((option, optIndex) => renderOption(option, optIndex))}
          </Primitive.Group>
      )}</Primitive.Viewport>
      <Primitive.ScrollDownButton className="ui-select-scroll"><ChevronDown size={17} aria-hidden="true" /></Primitive.ScrollDownButton>
    </Primitive.Content></Primitive.Portal>
  </Primitive.Root>;
}

export function RangeHandle({
  label, value, min, max, valueText, positionPercent, disabled = false, className = '', onKeyDown, onPointerDown, onPointerMove, onPointerUp, children,
}: {
  label: string; value: number; min: number; max: number; valueText: string; positionPercent: number;
  disabled?: boolean; className?: string;
  onKeyDown?: (event: KeyboardEvent<HTMLButtonElement>) => void;
  onPointerDown?: (event: PointerEvent<HTMLButtonElement>) => void;
  onPointerMove?: (event: PointerEvent<HTMLButtonElement>) => void;
  onPointerUp?: (event: PointerEvent<HTMLButtonElement>) => void;
  children?: ReactNode;
}) {
  return <button
    type="button"
    className={'ui-range-handle ' + className}
    role="slider"
    aria-label={label}
    aria-valuemin={min}
    aria-valuemax={max}
    aria-valuenow={value}
    aria-valuetext={valueText}
    disabled={disabled}
    style={{ left: positionPercent + '%' }}
    onKeyDown={onKeyDown}
    onPointerDown={onPointerDown}
    onPointerMove={onPointerMove}
    onPointerUp={onPointerUp}
  >{children}</button>;
}

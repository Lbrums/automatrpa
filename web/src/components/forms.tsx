// Small wrappers over React Aria form controls, so that the forms of the screens stay short. Labels come from
// the catalog through the callers (CA-016.3).
import type { ReactNode } from 'react';
import {
  Button,
  Checkbox,
  CheckboxGroup,
  Input,
  Label,
  ListBox,
  ListBoxItem,
  Popover,
  Select,
  SelectValue,
  Text,
  TextArea,
  TextField,
  type Key,
} from 'react-aria-components';

export function CheckBox({
  children,
  value,
  isSelected,
  onChange,
}: {
  children: ReactNode;
  value?: string;
  isSelected?: boolean;
  onChange?: (selected: boolean) => void;
}) {
  return (
    <Checkbox
      {...(value !== undefined ? { value } : {})}
      {...(isSelected !== undefined ? { isSelected } : {})}
      {...(onChange ? { onChange } : {})}
    >
      <span className="box" aria-hidden="true" />
      {children}
    </Checkbox>
  );
}

export function CheckGroup({
  label,
  options,
  value,
  onChange,
}: {
  label: string;
  options: readonly { id: string; label: string }[];
  value: readonly string[];
  onChange: (value: string[]) => void;
}) {
  return (
    <CheckboxGroup value={[...value]} onChange={onChange}>
      <Label>{label}</Label>
      {options.map((o) => (
        <CheckBox key={o.id} value={o.id}>
          {o.label}
        </CheckBox>
      ))}
    </CheckboxGroup>
  );
}

export function SelectField<K extends string>({
  label,
  options,
  value,
  onChange,
  isRequired,
}: {
  label: string;
  options: readonly { id: K; label: string }[];
  value: K | undefined;
  onChange: (value: K) => void;
  isRequired?: boolean;
}) {
  return (
    <Select
      selectedKey={value ?? null}
      isRequired={isRequired ?? false}
      onSelectionChange={(key: Key | null) => {
        const next = options.find((o) => o.id === key);
        if (next) onChange(next.id);
      }}
    >
      <Label>{label}</Label>
      <Button>
        <SelectValue />
      </Button>
      <Popover>
        <ListBox items={options}>{(o) => <ListBoxItem id={o.id}>{o.label}</ListBoxItem>}</ListBox>
      </Popover>
    </Select>
  );
}

export function TextInput({
  label,
  value,
  onChange,
  description,
  isRequired,
  type,
  maxLength,
  inputMode,
}: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  description?: string;
  isRequired?: boolean;
  type?: 'text' | 'datetime-local' | 'date' | 'number';
  maxLength?: number;
  inputMode?: 'numeric' | 'text';
}) {
  return (
    <TextField
      value={value}
      onChange={onChange}
      isRequired={isRequired ?? false}
      type={type ?? 'text'}
      {...(inputMode ? { inputMode } : {})}
    >
      <Label>{label}</Label>
      <Input {...(maxLength ? { maxLength } : {})} />
      {description ? <Text slot="description">{description}</Text> : null}
    </TextField>
  );
}

export function TextAreaInput({
  label,
  value,
  onChange,
  description,
  rows,
}: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  description?: string;
  rows?: number;
}) {
  return (
    <TextField value={value} onChange={onChange}>
      <Label>{label}</Label>
      <TextArea rows={rows ?? 6} spellCheck={false} />
      {description ? <Text slot="description">{description}</Text> : null}
    </TextField>
  );
}

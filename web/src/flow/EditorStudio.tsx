// The editor beside the drawing of what is typed, loaded with the reader of flow files.
import { useDeferredValue, useMemo, type ReactNode } from 'react';
import { readFlow } from './model';
import { Studio } from './Studio';

export default function EditorStudio({
  content,
  code,
  bar,
}: {
  content: string;
  code: ReactNode;
  bar: ReactNode;
}) {
  const text = useDeferredValue(content);
  const model = useMemo(() => readFlow(text), [text]);
  return <Studio model={model} initialView="code" code={code} bar={bar} />;
}

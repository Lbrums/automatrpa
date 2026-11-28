import { EditorState } from '@codemirror/state';
import { describe, expect, it } from 'vitest';
import { placeDiagnostics } from './CodeEditor';
import { crc32, zip } from './zip';

describe('the IDE ZIP and diagnostics placement', () => {
  it('computes the standard CRC-32 and writes a stored ZIP with UTF-8 names', () => {
    expect(crc32(new TextEncoder().encode('123456789'))).toBe(0xcbf43926);
    const bytes = zip([
      { path: 'manifest.json', text: '{}' },
      { path: 'código.py', text: 'print("olá")\n' },
    ]);
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    expect(view.getUint32(0, true)).toBe(0x04034b50);
    expect(view.getUint16(6, true) & 0x0800).toBe(0x0800);
    expect(view.getUint16(8, true)).toBe(0);
    // The end of central directory record counts both entries.
    const end = bytes.byteLength - 22;
    expect(view.getUint32(end, true)).toBe(0x06054b50);
    expect(view.getUint16(end + 10, true)).toBe(2);
    expect(new TextDecoder().decode(bytes)).toContain('código.py');
  });

  it('places a diagnostic at its line and column and keeps one outside the text on the last line', () => {
    const state = EditorState.create({ doc: 'a: 1\nsteps:\n  - id: x\n' });
    const [inside, beyond, bare] = placeDiagnostics(state, [
      { code: 'F104', message: 'm1', line: 3, column: 5 },
      { code: 'F001', message: 'm2', line: 99, column: 1 },
      { code: 'F002', message: 'm3' },
    ]);
    expect(inside).toMatchObject({ from: 16, to: 21, message: 'm1 (F104)', severity: 'error' });
    expect(beyond?.from).toBe(state.doc.line(state.doc.lines).from);
    expect(bare).toMatchObject({ from: 0, to: 4 });
  });
});

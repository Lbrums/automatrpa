// Log lines are untrusted (T-09): rendered as text, never as HTML, with invisible characters made visible.
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { I18nProvider } from '../i18n/I18n';
import type { LogLine } from './logStream';
import { LogView } from './LogView';
import { fieldsText, toDisplayText } from './logText';

function line(seq: number, message: string, extra: Partial<LogLine> = {}): LogLine {
  return { seq, at: '2026-11-12T10:00:00Z', level: 'info', source: 'stdout', message, ...extra };
}

function renderLines(lines: LogLine[]) {
  return render(
    <I18nProvider>
      <LogView lines={lines} label="log" />
    </I18nProvider>,
  );
}

describe('LogView', () => {
  it('renders markup in a message as literal text, creating no element', () => {
    const payload = '<img src=x onerror="window.__pwned=1"><script>window.__pwned=2</script><b>bold</b>';
    const { container } = renderLines([line(1, payload)]);
    expect(container.querySelector('img')).toBeNull();
    expect(container.querySelector('script')).toBeNull();
    expect(container.querySelector('b')).toBeNull();
    expect(container.querySelector('.log-message')?.textContent).toBe(payload);
    expect((window as unknown as { __pwned?: number }).__pwned).toBeUndefined();
  });

  it('renders structured fields as text too', () => {
    const { container } = renderLines([line(1, 'ok', { fields: { html: '<i>x</i>', n: 1 } })]);
    expect(container.querySelector('i')).toBeNull();
    expect(container.querySelector('.log-fields code')?.textContent).toBe('{"html":"<i>x</i>","n":1}');
  });

  it('shows level and source from the catalog and keeps the lines in order', () => {
    renderLines([line(1, 'first'), line(2, 'second', { level: 'error', source: 'stderr' })]);
    const items = screen.getAllByRole('listitem');
    expect(items.map((i) => i.querySelector('.log-message')?.textContent)).toEqual(['first', 'second']);
    expect(items[1]?.textContent).toContain('ERRO');
    expect(items[1]?.textContent).toContain('stderr');
  });

  it('marks a truncated line', () => {
    renderLines([line(1, 'long', { truncated: true })]);
    expect(screen.getByText('linha truncada')).toBeTruthy();
  });
});

describe('toDisplayText', () => {
  it('shows terminal escapes and control characters as visible symbols', () => {
    expect(toDisplayText('\u001b[31mred\u001b[0m')).toBe('␛[31mred␛[0m');
    expect(toDisplayText('a\rb\u0000c\u007f')).toBe('a␍b␀c␡');
    expect(toDisplayText('\u0085')).toBe('[U+0085]');
  });

  it('keeps tabs and line breaks', () => {
    expect(toDisplayText('a\tb\nc')).toBe('a\tb\nc');
  });

  it('neutralizes bidirectional overrides that could reorder what the user reads', () => {
    expect(toDisplayText('abc‮dcba‬')).toBe('abc[U+202E]dcba[U+202C]');
    expect(toDisplayText('⁦x⁩')).toBe('[U+2066]x[U+2069]');
  });

  it('makes zero-width, invisible, line-separator and tag characters visible', () => {
    expect(toDisplayText('a\u200Bb\u200Cc\u200Dd')).toBe('a[U+200B]b[U+200C]c[U+200D]d');
    expect(toDisplayText('\u2060\uFEFF\u00AD')).toBe('[U+2060][U+FEFF][U+00AD]');
    expect(toDisplayText('x\u2028y\u2029z')).toBe('x[U+2028]y[U+2029]z');
    expect(toDisplayText('flag\u{E0067}\u{E007F}')).toBe('flag[U+E0067][U+E007F]');
  });

  it('leaves ordinary text, accents and emoji alone', () => {
    expect(toDisplayText('Execução concluída ✓ 🚀')).toBe('Execução concluída ✓ 🚀');
  });

  it('formats empty fields as nothing', () => {
    expect(fieldsText(null)).toBeUndefined();
    expect(fieldsText({})).toBeUndefined();
  });
});

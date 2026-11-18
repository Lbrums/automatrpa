// Log lines come from untrusted step code (T-09). They are rendered as React text nodes, never as markup;
// this function also makes invisible characters visible, so a line cannot hide or reorder what the user reads
// (control characters, terminal escapes, bidirectional overrides, zero-width and other invisible characters).

const BIDI_CONTROLS = /[\u061C\u200E\u200F\u202A-\u202E\u2066-\u2069]/g;
// Invisible or line-breaking format characters: soft hyphen, zero-width space, non-joiner and joiner, word
// joiner, byte order mark, line and paragraph separators, and the tag characters (U+E0000 to U+E007F).
const INVISIBLE = /[\u00AD\u200B-\u200D\u2060\uFEFF\u2028\u2029]|[\u{E0000}-\u{E007F}]/gu;
// C0 controls except tab and line feed, DEL and C1 controls: matching them is the point of this pattern.
// eslint-disable-next-line no-control-regex
const CONTROLS = /[\u0000-\u0008\u000B-\u001F\u007F-\u009F]/g;

function codePoint(ch: string): string {
  return (ch.codePointAt(0) ?? 0).toString(16).toUpperCase().padStart(4, '0');
}

export function toDisplayText(message: string): string {
  return message
    .replace(CONTROLS, (ch) => {
      const code = ch.charCodeAt(0);
      // C0 controls and DEL have printable "control pictures" (U+2400 block).
      if (code < 0x20) return String.fromCharCode(0x2400 + code);
      if (code === 0x7f) return '␡';
      return `[U+${codePoint(ch)}]`;
    })
    .replace(BIDI_CONTROLS, (ch) => `[U+${codePoint(ch)}]`)
    .replace(INVISIBLE, (ch) => `[U+${codePoint(ch)}]`);
}

/** Fields of a structured line, as one line of JSON text. */
export function fieldsText(fields: Record<string, unknown> | null | undefined): string | undefined {
  if (!fields || Object.keys(fields).length === 0) return undefined;
  try {
    return toDisplayText(JSON.stringify(fields));
  } catch {
    return undefined;
  }
}

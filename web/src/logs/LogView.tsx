import type { MessageId } from '../i18n/messages';
import { useFormatDateTime, useT } from '../i18n/I18n';
import type { LogLine } from './logStream';
import { fieldsText, toDisplayText } from './logText';

/**
 * Lines of an attempt log. Every part of a line is untrusted (T-09) and goes into the page as a React text
 * node: never as HTML, never as an attribute that a browser would interpret.
 */
export function LogView({ lines, label }: { lines: readonly LogLine[]; label: string }) {
  const t = useT();
  const formatDateTime = useFormatDateTime();
  return (
    <ol className="log" aria-label={label}>
      {lines.map((line) => {
        const fields = fieldsText(line.fields);
        return (
          <li key={line.seq} className="log-line" data-level={line.level}>
            <time className="log-time" dateTime={line.at}>
              {formatDateTime(line.at)}
            </time>
            <span className="log-level">{t(`logLevel.${line.level}` satisfies MessageId)}</span>
            <span className="log-source">{t(`logSource.${line.source}` satisfies MessageId)}</span>
            <span className="log-message">{toDisplayText(line.message)}</span>
            {line.truncated ? <span className="log-truncated">{t('logs.truncated')}</span> : null}
            {fields !== undefined ? (
              <span className="log-fields">
                <span className="visually-hidden">{t('logs.fields')}</span>
                <code>{fields}</code>
              </span>
            ) : null}
          </li>
        );
      })}
    </ol>
  );
}

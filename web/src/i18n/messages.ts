// Message catalogs (RNF-017, CA-016.3). Every user-visible text lives in a catalog; components refer to it
// by id only, and the ids are type-checked. v1 ships pt-BR only (RNF-017).
import ptBR from './pt-BR.json';

export type MessageId = keyof typeof ptBR;
export type Catalog = Record<MessageId, string>;

export const DEFAULT_LOCALE = 'pt-BR';
export const catalogs: Record<string, Catalog> = { 'pt-BR': ptBR };

export function isMessageId(id: string): id is MessageId {
  return Object.prototype.hasOwnProperty.call(ptBR, id);
}

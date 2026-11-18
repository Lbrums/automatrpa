// Style nonce of the Content Security Policy (ADR-008). The core renders index.html per response and puts a
// fresh nonce in <meta name="csp-nonce">; the build leaves the placeholder below. The application's own CSS is
// an external stylesheet (style-src 'self'), but React Aria injects <style> elements at run time (press and
// scroll-lock handling in usePress and usePreventScroll) and gives them the nonce it reads from that same
// <meta name="csp-nonce" content>, so the nonce is needed today. Our own code that creates a <style> element
// (CodeMirror in the IDE, later) takes the nonce from here.
export const CSP_NONCE_PLACEHOLDER = '__CSP_NONCE__';

export function getCspNonce(doc: Document = document): string | undefined {
  const value = doc.querySelector<HTMLMetaElement>('meta[name="csp-nonce"]')?.content ?? '';
  // The placeholder means the page was not rendered by the core (for example a static preview): no nonce.
  if (value === '' || value === CSP_NONCE_PLACEHOLDER) return undefined;
  return value;
}

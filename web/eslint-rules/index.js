// Project lint rules (ADR-008 "Regras para a interface", T-09, CA-016.3).
//
// no-raw-html: data never becomes markup. Forbids dangerouslySetInnerHTML (JSX or createElement props),
//   writing innerHTML/outerHTML, insertAdjacentHTML, setHTMLUnsafe, document.write/writeln,
//   createContextualFragment and DOMParser.
// no-literal-text: no user-visible text in code. Forbids JSX text with letters or digits, and string or
//   template literals with letters, as JSX children or in the attributes that browsers show or announce,
//   also through the branches of conditional and logical expressions.

const HTML_SINKS = new Set(['innerHTML', 'outerHTML']);
const HTML_METHODS = new Set(['insertAdjacentHTML', 'createContextualFragment', 'setHTMLUnsafe']);
const DOCUMENT_WRITE = new Set(['write', 'writeln']);
const VISIBLE_ATTRIBUTES = new Set([
  'aria-label',
  'aria-description',
  'aria-placeholder',
  'aria-roledescription',
  'aria-valuetext',
  'alt',
  'label',
  'placeholder',
  'title',
  'textValue',
]);
const HAS_TEXT = /[\p{L}\p{N}]/u;

function propertyName(node) {
  if (!node) return undefined;
  if (node.type === 'Identifier') return node.name;
  if (node.type === 'Literal' && typeof node.value === 'string') return node.value;
  return undefined;
}

const noRawHtml = {
  meta: {
    type: 'problem',
    docs: { description: 'Forbid inserting HTML built from data (T-09).' },
    schema: [],
    messages: {
      forbidden: '{{what}} inserts HTML into the page; render data as text instead (T-09, ADR-008).',
    },
  },
  create(context) {
    const report = (node, what) => context.report({ node, messageId: 'forbidden', data: { what } });
    return {
      JSXAttribute(node) {
        if (node.name && node.name.name === 'dangerouslySetInnerHTML')
          report(node, 'dangerouslySetInnerHTML');
      },
      Property(node) {
        if (propertyName(node.key) === 'dangerouslySetInnerHTML') report(node, 'dangerouslySetInnerHTML');
      },
      AssignmentExpression(node) {
        const target = node.left;
        if (target.type === 'MemberExpression' && HTML_SINKS.has(propertyName(target.property) ?? '')) {
          report(node, propertyName(target.property));
        }
      },
      CallExpression(node) {
        const callee = node.callee;
        if (callee.type === 'MemberExpression') {
          const name = propertyName(callee.property);
          if (name && HTML_METHODS.has(name)) report(node, name);
          const isDocument = callee.object.type === 'Identifier' && callee.object.name === 'document';
          if (name && isDocument && DOCUMENT_WRITE.has(name)) report(node, `document.${name}`);
        }
      },
      NewExpression(node) {
        if (node.callee.type === 'Identifier' && node.callee.name === 'DOMParser') report(node, 'DOMParser');
      },
    };
  },
};

/**
 * True when an expression rendered as a JSX child can produce literal text: a string or template literal
 * with letters or digits, directly or through the branches of `?:`, `&&`, `||` and `??` (a condition or
 * the left side of `&&` is not rendered and is not checked).
 */
function renderedText(e) {
  if (!e) return false;
  switch (e.type) {
    case 'Literal':
      return typeof e.value === 'string' && HAS_TEXT.test(e.value);
    case 'TemplateLiteral':
      return e.quasis.some((q) => HAS_TEXT.test(q.value.cooked ?? ''));
    case 'ConditionalExpression':
      return renderedText(e.consequent) || renderedText(e.alternate);
    case 'LogicalExpression':
      return e.operator === '&&' ? renderedText(e.right) : renderedText(e.left) || renderedText(e.right);
    default:
      return false;
  }
}

const noLiteralText = {
  meta: {
    type: 'problem',
    docs: { description: 'Forbid user-visible text outside the message catalogs (RNF-017, CA-016.3).' },
    schema: [],
    messages: {
      literal: 'User-visible text must come from the message catalog (src/i18n), not from code (CA-016.3).',
    },
  },
  create(context) {
    const report = (node) => context.report({ node, messageId: 'literal' });
    return {
      JSXText(node) {
        if (HAS_TEXT.test(node.value)) report(node);
      },
      JSXExpressionContainer(node) {
        const parent = node.parent;
        const e = node.expression;
        const isChild = parent && (parent.type === 'JSXElement' || parent.type === 'JSXFragment');
        if (!isChild) return;
        if (renderedText(e)) report(node);
      },
      JSXAttribute(node) {
        const name = node.name && node.name.type === 'JSXIdentifier' ? node.name.name : undefined;
        if (!name || !VISIBLE_ATTRIBUTES.has(name) || !node.value) return;
        const v = node.value;
        if (v.type === 'Literal' && typeof v.value === 'string' && HAS_TEXT.test(v.value)) report(node);
        if (v.type === 'JSXExpressionContainer' && renderedText(v.expression)) report(node);
      },
    };
  },
};

export default {
  meta: { name: 'automatrpa' },
  rules: { 'no-raw-html': noRawHtml, 'no-literal-text': noLiteralText },
};

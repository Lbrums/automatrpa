import type { Rule } from 'eslint';

declare const plugin: {
  meta: { name: string };
  rules: { 'no-raw-html': Rule.RuleModule; 'no-literal-text': Rule.RuleModule };
};
export default plugin;

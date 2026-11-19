import js from '@eslint/js';
import reactHooks from 'eslint-plugin-react-hooks';
import globals from 'globals';
import tseslint from 'typescript-eslint';
import automatrpa from './eslint-rules/index.js';

export default tseslint.config(
  { ignores: ['dist/', 'coverage/', 'test-results/', 'playwright-report/', 'src/api/schema.gen.ts'] },
  js.configs.recommended,
  ...tseslint.configs.strict,
  {
    files: ['**/*.{ts,tsx,js,mjs}'],
    languageOptions: {
      ecmaVersion: 2023,
      sourceType: 'module',
      globals: { ...globals.browser, ...globals.node },
    },
    plugins: { 'react-hooks': reactHooks, automatrpa },
    rules: {
      ...reactHooks.configs.recommended.rules,
      // T-09 and the CSP without 'unsafe-eval' (ADR-008): no code from strings, no HTML from data.
      'no-eval': 'error',
      'no-implied-eval': 'error',
      'no-new-func': 'error',
      'no-script-url': 'error',
      'automatrpa/no-raw-html': 'error',
    },
  },
  {
    // Screens and components: every visible text comes from the catalog (CA-016.3).
    files: ['src/**/*.tsx'],
    ignores: ['src/**/*.test.tsx'],
    rules: { 'automatrpa/no-literal-text': 'error' },
  },
  {
    // The rule tests hold the forbidden patterns on purpose, as data.
    files: ['tests/lint-rules.test.ts'],
    rules: { 'automatrpa/no-raw-html': 'off' },
  },
);

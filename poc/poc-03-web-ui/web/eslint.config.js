import js from '@eslint/js';
import tseslint from 'typescript-eslint';
import react from 'eslint-plugin-react';
import hooks from 'eslint-plugin-react-hooks';
import a11y from 'eslint-plugin-jsx-a11y';
import globals from 'globals';

// Static analysis that enforces ADR-008 rules: no HTML from data, no eval (T-09, CA-016.4), no hard-coded
// visible text in JSX (CA-016.3), accessibility lint (RNF-013).
export default tseslint.config(
  { ignores: ['dist', 'node_modules', 'src/api/schema.d.ts', 'test-results', 'playwright-report'] },
  js.configs.recommended,
  ...tseslint.configs.strict,
  {
    files: ['src/**/*.{ts,tsx}'],
    languageOptions: { globals: globals.browser },
    settings: { react: { version: 'detect' } },
    plugins: { react, 'react-hooks': hooks, 'jsx-a11y': a11y },
    rules: {
      ...hooks.configs.recommended.rules,
      ...a11y.flatConfigs.recommended.rules,
      // With noUncheckedIndexedAccess, a checked index often needs '!'; the type checker stays strict.
      '@typescript-eslint/no-non-null-assertion': 'off',
      'react/no-danger': 'error',
      'react/jsx-no-literals': ['error', { noStrings: true, ignoreProps: true, allowedStrings: [' '] }],
      'react/jsx-no-script-url': 'error',
      'react/jsx-no-target-blank': 'error',
      'no-eval': 'error',
      'no-implied-eval': 'error',
      'no-new-func': 'error',
      'no-restricted-properties': [
        'error',
        { property: 'innerHTML', message: 'Render untrusted data as text (T-09).' },
        { property: 'outerHTML', message: 'Render untrusted data as text (T-09).' },
        { property: 'insertAdjacentHTML', message: 'Render untrusted data as text (T-09).' },
      ],
      'no-restricted-syntax': ['error', { selector: "CallExpression[callee.property.name='write'][callee.object.name='document']", message: 'No document.write.' }],
    },
  },
  {
    files: ['tests/**/*.ts', '*.config.ts'],
    languageOptions: { globals: globals.node },
    rules: { '@typescript-eslint/no-non-null-assertion': 'off' },
  },
);

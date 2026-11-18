// The project lint rules catch what they promise (ADR-008 rules for the interface, T-09, CA-016.3).
import { RuleTester } from 'eslint';
import { describe, it } from 'vitest';
import automatrpa from '../eslint-rules/index.js';

RuleTester.describe = describe;
RuleTester.it = it;
RuleTester.itOnly = it.only;

const tester = new RuleTester({
  languageOptions: {
    ecmaVersion: 2023,
    sourceType: 'module',
    parserOptions: { ecmaFeatures: { jsx: true } },
  },
});

tester.run('no-raw-html', automatrpa.rules['no-raw-html'], {
  valid: [
    'const a = <p>{message}</p>;',
    'element.textContent = message;',
    'process.stdout.write(text);',
    'const props = { children: message };',
  ],
  invalid: [
    { code: 'const a = <div dangerouslySetInnerHTML={{ __html: x }} />;', errors: 1 },
    { code: "React.createElement('div', { dangerouslySetInnerHTML: { __html: x } });", errors: 1 },
    { code: "React.createElement('div', { 'dangerouslySetInnerHTML': { __html: x } });", errors: 1 },
    { code: 'element.innerHTML = x;', errors: 1 },
    { code: 'element.outerHTML = x;', errors: 1 },
    { code: "element['innerHTML'] = x;", errors: 1 },
    { code: "element.insertAdjacentHTML('beforeend', x);", errors: 1 },
    { code: 'element.setHTMLUnsafe(x);', errors: 1 },
    { code: 'document.write(x);', errors: 1 },
    { code: 'range.createContextualFragment(x);', errors: 1 },
    { code: 'new DOMParser().parseFromString(x, "text/html");', errors: 1 },
  ],
});

tester.run('no-literal-text', automatrpa.rules['no-literal-text'], {
  valid: [
    'const a = <p>{t("runs.heading")}</p>;',
    'const a = <span aria-hidden="true">—</span>;',
    'const a = <p>{" "}</p>;',
    'const a = <div className="toolbar" data-state="queued" />;',
    'const a = <Link aria-label={t("x")} href="/runs" />;',
    'const a = <p>{ok ? t("a") : t("b")}</p>;',
    'const a = <p>{kind === "run" && t("a")}</p>;',
    'const a = <p>{label ?? "—"}</p>;',
  ],
  invalid: [
    { code: 'const a = <p>Execuções</p>;', errors: 1 },
    { code: 'const a = <p>{"Execuções"}</p>;', errors: 1 },
    { code: 'const a = <p>{`Run ${n}`}</p>;', errors: 1 },
    { code: 'const a = <button aria-label="Fechar" />;', errors: 1 },
    { code: 'const a = <input placeholder={"Buscar"} />;', errors: 1 },
    { code: 'const a = <img alt="logo" />;', errors: 1 },
    { code: 'const a = <p title="Dica">{x}</p>;', errors: 1 },
    { code: 'const a = <p>3 itens</p>;', errors: 1 },
    { code: 'const a = <p>{ok ? "Sim" : t("no")}</p>;', errors: 1 },
    { code: 'const a = <p>{ok ? t("yes") : `Não ${n}`}</p>;', errors: 1 },
    { code: 'const a = <p>{ok && "Pronto"}</p>;', errors: 1 },
    { code: 'const a = <p>{name || "Sem nome"}</p>;', errors: 1 },
    { code: 'const a = <p>{name ?? "Sem nome"}</p>;', errors: 1 },
    { code: 'const a = <p title={ok ? "Dica" : t("x")}>{x}</p>;', errors: 1 },
  ],
});

// The structure of a flow beside its diagram and the properties of the chosen step. Read from the text of the
// file; nothing here edits or checks it.
import { useState, type ReactNode } from 'react';
import { ToggleButton, ToggleButtonGroup } from 'react-aria-components';
import { Icon } from '../components/Icon';
import { useT } from '../i18n/I18n';
import { allSteps, type Branch, type FlowModel, type FlowStep } from './model';

function useKindLabel() {
  const t = useT();
  return (step: FlowStep) =>
    step.kind === 'step' ? step.uses : t(`studio.kind.${step.kind}`) + (step.uses ? ` ${step.uses}` : '');
}

function Outline({
  model,
  selected,
  onSelect,
}: {
  model: FlowModel;
  selected: string | undefined;
  onSelect: (id: string) => void;
}) {
  const t = useT();
  const group = (title: string, steps: readonly FlowStep[]) =>
    steps.length === 0 ? null : (
      <>
        <p aria-hidden="true">{title}</p>
        {allSteps(steps).map(({ step, depth }) => (
          <ToggleButton
            key={step.id}
            className={`rail-item depth-${Math.min(depth, 3)}`}
            isSelected={selected === step.id}
            onChange={() => onSelect(step.id)}
          >
            {step.id}
          </ToggleButton>
        ))}
      </>
    );
  return (
    <div className="rail outline" role="group" aria-label={t('studio.outline')}>
      {group(t('studio.steps'), model.steps)}
      {group(t('studio.finally'), model.finallySteps)}
    </div>
  );
}

function Steps({
  steps,
  selected,
  onSelect,
}: {
  steps: readonly FlowStep[];
  selected: string | undefined;
  onSelect: (id: string) => void;
}) {
  const t = useT();
  const kindLabel = useKindLabel();
  const label = (b: Branch) => t(`studio.branch.${b.label.kind}`, { text: b.label.text });
  return (
    <ol className="nodes">
      {steps.map((step) => (
        <li key={step.id}>
          <ToggleButton className="node" isSelected={selected === step.id} onChange={() => onSelect(step.id)}>
            <Icon name={step.branches.length > 0 ? 'flows' : 'runs'} />
            <span>
              <strong>{step.id}</strong>
              <small>{kindLabel(step)}</small>
            </span>
            {step.credentials.length > 0 ? <Icon name="lock" /> : null}
          </ToggleButton>
          {step.branches.length > 0 ? (
            <div className="branches">
              {step.branches.map((b, i) => (
                <div className="branch" key={i}>
                  <p>{label(b)}</p>
                  <Steps steps={b.steps} selected={selected} onSelect={onSelect} />
                </div>
              ))}
            </div>
          ) : null}
        </li>
      ))}
    </ol>
  );
}

function Properties({ step }: { step: FlowStep | undefined }) {
  const t = useT();
  const kindLabel = useKindLabel();
  if (!step) return <p className="muted">{t('studio.choose')}</p>;
  const list = (items: [string, string][]) => (
    <dl>
      {items.map(([name, text]) => (
        <div key={name}>
          <dt>{name}</dt>
          <dd>
            <code>{text}</code>
          </dd>
        </div>
      ))}
    </dl>
  );
  return (
    <>
      <h2>{step.id}</h2>
      <p className="muted">{kindLabel(step)}</p>
      {step.credentials.length > 0 ? (
        <>
          <h3>{t('studio.credentials')}</h3>
          {list(step.credentials)}
          <p className="muted">{t('studio.secretNote')}</p>
        </>
      ) : null}
      {step.properties.length > 0 ? (
        <>
          <h3>{t('studio.properties')}</h3>
          {list(step.properties)}
        </>
      ) : null}
    </>
  );
}

/**
 * `code` is the technical view (the read-only text or the editor); `visual` is drawn here. `extra` goes under the
 * properties of the chosen step.
 */
export function Studio({
  model,
  code,
  initialView,
  bar,
  extra,
}: {
  model: FlowModel;
  code: ReactNode;
  initialView: 'visual' | 'code';
  bar?: ReactNode;
  extra?: ReactNode;
}) {
  const t = useT();
  const [view, setView] = useState(initialView);
  const [chosen, setChosen] = useState<string | undefined>(undefined);
  const every = allSteps([...model.steps, ...model.finallySteps]);
  const selected = every.find((s) => s.step.id === chosen)?.step ?? every[0]?.step;
  return (
    <div className="studio">
      <Outline model={model} selected={selected?.id} onSelect={setChosen} />
      <div className="stage">
        <div className="stage-bar">
          <ToggleButtonGroup
            className="segmented"
            aria-label={t('studio.view')}
            selectionMode="single"
            disallowEmptySelection
            selectedKeys={[view]}
            onSelectionChange={(keys) => setView(keys.has('code') ? 'code' : 'visual')}
          >
            <ToggleButton id="visual">{t('studio.view.visual')}</ToggleButton>
            <ToggleButton id="code">{t('studio.view.code')}</ToggleButton>
          </ToggleButtonGroup>
          {bar}
        </div>
        {/* The code stays mounted: an editor keeps what was typed while the diagram is shown. */}
        <div hidden={view !== 'code'}>{code}</div>
        {view === 'visual' ? (
          <div className="graph">
            {every.length === 0 ? <p className="muted">{t('studio.empty')}</p> : null}
            <Steps steps={model.steps} selected={selected?.id} onSelect={setChosen} />
            {model.finallySteps.length > 0 ? (
              <div className="finally">
                <p>{t('studio.finally')}</p>
                <Steps steps={model.finallySteps} selected={selected?.id} onSelect={setChosen} />
              </div>
            ) : null}
          </div>
        ) : null}
      </div>
      <div className="inspector">
        <section className="panel" aria-label={t('studio.inspector')}>
          <Properties step={selected} />
        </section>
        {extra}
      </div>
    </div>
  );
}

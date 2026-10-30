import { Decoration, MatchDecorator, ViewPlugin, type DecorationSet, type EditorView, type ViewUpdate } from '@codemirror/view';

// Highlights ${{ ... }} expressions (CEL) inside YAML values; $${{ is the literal escape and is not highlighted.
const expression = Decoration.mark({ class: 'cm-cel' });
const matcher = new MatchDecorator({ regexp: /(?<!\$)\$\{\{[^\n]*?\}\}/g, decoration: () => expression });

export const celHighlight = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    constructor(view: EditorView) {
      this.decorations = matcher.createDeco(view);
    }
    update(u: ViewUpdate) {
      this.decorations = matcher.updateDeco(u, this.decorations);
    }
  },
  { decorations: (v) => v.decorations },
);

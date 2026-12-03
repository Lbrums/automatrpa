# Accessibility review of the main screens (WCAG 2.2 AA)

Status: M8, 29/11/2026, completed by DEC-158; screen reader and contrast pass by the development agent on
03/12/2026 (DEC-161, item 3, section 4). Requirement: RNF-013 (WCAG 2.2 level AA; acceptance: the automatic check
finds no critical error, and the main screens are reviewed by hand). This review was done by the development agent
in headless Chromium with the keyboard, the browser's measurements and its accessibility tree. **No person
listened with NVDA and no real Windows contrast theme was looked at**: section 4 says what the pass of 03/12/2026
covers and what still needs a person.

## 1. Screens and method

Screens reviewed, in the pt-BR interface against the fake core of the end-to-end tests:

- login;
- run history and queue;
- run detail;
- attempt logs;
- flows;
- flow notifications;
- schedules, schedule detail, schedule form and the delete confirmation;
- calendars and calendar detail;
- health and metrics;
- promotions;
- my account;
- the IDE.

Method:

1. **axe-core** on every screen above, in `web/e2e/app.spec.ts`,
   `CA_016_5_the_main_screens_pass_the_automatic_accessibility_check`. It fails on any critical or serious
   violation.
2. **Checks axe does not make**, each one now an end-to-end test in `web/e2e/wcag.spec.ts`:
   - title of each screen;
   - keyboard login and menu;
   - skip link and visible focus;
   - reflow at 320 CSS pixels;
   - target size;
   - text spacing;
   - contrast in the dark theme (axe with `prefers-color-scheme: dark`);
   - the selected state and the focus under Windows high contrast (`forced-colors: active`).
3. **Reading the components** for the criteria that need judgement (section 3).

## 2. Findings and fixes

| # | Criterion | Finding | Fix | Test |
| --- | --- | --- | --- | --- |
| A-1 | 2.4.2 Page titled | Every screen had the same title, "AutomatRPA" | The title is now "<heading of the screen> – AutomatRPA". It follows the screen's h1 (or the login's heading) as the screen renders | `RNF_013_each_screen_has_its_own_title` |
| A-2 | 1.4.10 Reflow | At 320 CSS pixels the main menu did not wrap, and every screen scrolled sideways (about 420 px of content) | The menu wraps | `RNF_013_the_screens_reflow_at_320_pixels_and_their_controls_are_24_pixels` |
| A-3 | 2.5.8 Target size (minimum) | Menu links were 20 px high, filter selects 19 px, and the calendar checkboxes 13 × 13 px | Menu links, selects, checkboxes and radio buttons are now at least 24 × 24 px | same test |
| A-4 | 1.4.1 Use of color, 1.4.11 Non-text contrast (Windows high contrast) | Under `forced-colors` the browser replaced the background of a checked radio button or checkbox and of the selected list item with the page's color: the selection disappeared | Those states use system colors (`SelectedItem`, `Highlight`) under `forced-colors`; primary buttons and badges get a border | `RNF_013_windows_high_contrast_keeps_the_selected_state_and_the_focus_visible` (fails without the fix) |
| A-5 | 2.2.1 Timing adjustable | The session ended after 30 minutes idle with no warning | A dialog (`role="alertdialog"`) warns two minutes before the end and **Continuar conectado** extends the session with one action (DEC-158) | `RNF_013_warns_before_the_idle_session_ends_and_extends_it_with_one_action` (`web/tests/app.test.tsx`) |
| A-6 | 1.3.1 Info and relationships, 4.1.2 Name, role, value (screen reader) | A time an attempt or run does not have (not started, not finished) was a dash hidden from assistive technology, so a screen reader read an empty definition | The dash stays on screen, and a screen reader reads "não informado" | `RNF_013_screen_reader_logs_read_as_text_with_the_attempt_error_and_no_empty_value` |

The data grids (run history, flows, holidays, metrics) are two-dimensional tables. The 1.4.10 exception
covers them, so they keep their own horizontal scroll inside `main`.

## 3. Criteria checked

✓ means verified on the screens above. "Pending" means it needs a person or another platform.

| Criterion | Result | How |
| --- | --- | --- |
| 1.1.1 Non-text content | ✓ | axe; the interface has no informative image without text |
| 1.3.1 Info and relationships | ✓ | axe; grids with names, labelled fields, headings in order |
| 1.4.3 Contrast (minimum) | ✓ in both themes | axe, in the light theme (CA-016.5) and in the dark theme (`RNF_013_the_dark_theme_passes_the_contrast_check_on_the_main_screens`) |
| 1.4.4 Resize text | ✓ | sizes in rem; reflow checked at 320 px, which is 400% of 1280 px |
| 1.4.10 Reflow | ✓ after A-2 | test |
| 1.4.11 Non-text contrast | ✓ focus outline | 3 px outline in the focus color of each theme; other control borders not measured |
| 1.4.12 Text spacing | ✓ | test with the values of the criterion, nothing cut off |
| 1.4.13 Content on hover or focus | ✓ | no tooltip; the IDE's completion list and the select popovers close with Esc |
| 2.1.1 Keyboard | ✓ | test (login and menu); React Aria components for the grids, selects and dialogs |
| 2.1.2 No keyboard trap | ✓ | React Aria dialogs return the focus; the IDE editor does not bind Tab, so Tab leaves it |
| 2.2.1 Timing adjustable | ✓ after A-5 | the idle timeout is a security limit (RF-019), but none of the exceptions of the criterion covers it, so the interface warns and lets the person extend it (DEC-158) |
| 2.4.1 Bypass blocks | ✓ | test (skip link to `main`) |
| 2.4.2 Page titled | ✓ after A-1 | test |
| 2.4.3 Focus order | ✓ | DOM order equals the visual order |
| 2.4.6 Headings and labels | ✓ | one h1 per screen |
| 2.4.7 Focus visible | ✓ | test (3 px outline) |
| 2.4.11 Focus not obscured (minimum) | ✓ | no sticky header or overlay over the content |
| 2.5.7 Dragging movements | ✓ | no drag interaction |
| 2.5.8 Target size (minimum) | ✓ after A-3 | test; links inside a sentence are exempt |
| 3.1.1 Language of page | ✓ | `lang="pt-BR"` |
| 3.2.6 Consistent help | n/a | no help mechanism on the screens |
| 3.3.1 Error identification and 3.3.3 suggestion | ✓ | the forms show the API's message as text; the login error is in a `role="alert"` region |
| 3.3.7 Redundant entry and 3.3.8 accessible authentication | ✓ | the browser's password manager is not blocked; the second factor is a code that can be pasted |
| 4.1.2 Name, role, value | ✓ | axe; React Aria |
| 4.1.3 Status messages | ✓ | state and outage notices in `role="status"` regions |
| Screen reader (NVDA, JAWS or Narrator) | ✓ in the accessibility tree after A-6; listening **pending** | `web/e2e/screen-reader.spec.ts` checks the names, roles, states and live regions of section 4 in Chromium's accessibility tree; a person listening with NVDA is still pending (section 4) |
| Windows high contrast (`forced-colors`) | ✓ after A-4 in Chromium's emulation | test; a look with the real Windows themes is still pending (section 4) |

## 4. Screen reader and contrast pass

### 4.1 What the pass of 03/12/2026 covers (DEC-161, item 3)

The maintainer asked the development agent to make the pass of this section as close to NVDA and the Windows
contrast themes as it could. A screen reader reads the page through the browser's accessibility tree, so
`web/e2e/screen-reader.spec.ts` checks, in Chromium's tree, each task of the table in 4.3:

| Test | What it checks |
| --- | --- |
| `RNF_013_screen_reader_sign_in_names_the_fields_and_reads_a_refusal_at_once` | the form "Entrar", the fields "Usuário" and "Senha" by name, a wrong password in `role="alert"` |
| `RNF_013_screen_reader_menu_history_and_run_detail_read_by_name_and_in_order` | the landmark "Navegação principal" with the current screen as `aria-current="page"`, the history grid by name with its column headers, the state of a run as text, the run's headings in order and the live-update notice in `role="status"` |
| `RNF_013_screen_reader_logs_read_as_text_with_the_attempt_error_and_no_empty_value` | the attempt's heading, the masked error of the attempt as text (DEC-161), "não informado" for a missing time (A-6), the end of the log in `role="status"`, and a hostile log line read as text |
| `RNF_013_screen_reader_schedule_form_names_each_field_and_reads_a_refused_save` | each field by its label, the radio group "Horários" with its checked radio, the calendar by its name, and a save the API refuses read in `role="alert"` |
| `RNF_013_screen_reader_ide_editor_is_an_editable_text_with_the_cores_diagnostics` | the editor as an editable text box by name, and the core's diagnostics in a region whose `role="status"` announces "Nenhum problema encontrado." |

The session warning (a `role="alertdialog"` with the focus on **Continuar conectado**) is checked by
`RNF_013_warns_before_the_idle_session_ends_and_extends_it_with_one_action` (`web/tests/app.test.tsx`).
The contrast side stays as in section 3: axe in the light and dark themes, and the selected state and the focus
under `forced-colors: active`.

Finding of the pass: A-6 (section 2), fixed.

### 4.2 What it does not cover

- **Listening.** The tests read what NVDA would get, not what it says: the speech order, the verbosity, the
  browse and focus modes of NVDA and the announcements of Edge or Firefox themselves are not checked. The agent
  has no Windows desktop session and no audio, so NVDA was not run.
- **The real Windows contrast themes.** `forced-colors: active` in Chromium emulates them with one palette; the
  themes of Windows (Aquatic, Desert, Dusk, Night sky) were not looked at.

### 4.3 What a person still has to do

1. **NVDA with Edge or Firefox on Windows Server:**
   - sign in;
   - open a run and its logs;
   - change a schedule;
   - publish a flow in the IDE.

   Listen for the names, states and announcements below.
2. **The same screens with a Windows contrast theme on** (Settings, Accessibility, Contrast themes), in Edge.
   Record any finding in this document and as an issue.

What to listen for in step 1, screen by screen:

| Task | Expected announcement |
| --- | --- |
| Sign in | the fields "Usuário" and "Senha" by name; a wrong password reads the error at once (`role="alert"`) |
| Menu | the landmark "Navegação principal", each link by name, the current screen as the current page |
| Run history | the grid by name, its column headers, and the state of each run as text |
| Run detail and logs | the headings in order, the attempt's error as text, and the log lines as text; notices of the log (`role="status"`) read without moving the focus |
| Change a schedule | each field by its label, each radio group by its label; a refused save reads the API's message (`role="alert"`) |
| IDE | the editor as an editable text area, and the diagnostics that come from the core |
| Session about to end | the dialog "Sua sessão vai expirar" read when it opens, with the focus on **Continuar conectado** |

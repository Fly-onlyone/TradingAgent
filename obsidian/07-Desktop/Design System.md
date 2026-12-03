---
tags: [desktop, ui, theme]
---

# Design System

> The look of the app is the look of the previous UI (React, Material UI 6, framer-motion), rebuilt
> for Avalonia. Code: `src/TradingAgent.App/Theme`, `Controls`, `Motion`, `Effects`.

The source of the numbers is the old frontend, last present at commit `9582f8a` under `frontend/`
(`git show 9582f8a:frontend/src/theme/presets.ts`). That holds for primary, backgrounds, text, glass,
status and trading colours. Each theme's secondary and accent, and the flowing line, are this app's
own (see Colour roles). No theme package is used: the Material packages
for Avalonia differ from Material UI in ripple, shadows, icons and text field, so the kit is written
by hand.

## Presets

Four looks, dark only: Solar (default), Glacier, Jade, Eclipse. `ThemePreset` holds their base
values. `ThemeBuilder.Build` works out everything else (translucent surfaces, gradients, shadows,
corner radii) as the old palette and component files did, and returns one resource dictionary.
`ShellApp.ApplyTheme` swaps that dictionary.

- Every reference to a theme resource is a `DynamicResource`. A `StaticResource` would not follow a
  theme switch. A test fails when a view asks for a key the builder does not make.
- Key names: `PrimaryBrush` and `PrimaryColor`, `Primary15Brush` (the colour at 15 %), `CardBrush`,
  `CardShadow`, `RadiusBase`, `RadiusCard`.
- Shadows are CSS values. `ThemeBuilder.CssBlur` converts the blur, because Avalonia and a browser
  turn a blur radius into softness differently.
- Two states of one shadow have the same layers in the same order, or the transition between them
  jumps.
- The flowing line (`GradientAccentStops`) is built by `ThemeBuilder.AccentStops`, not typed per
  preset: primary dark, primary, secondary, accent, primary dark. It ends in the colour it starts
  with because the line slides, and a seam would pass otherwise.

## Colour roles

Each theme has three brand colours with a job each. In the old values a theme read as one colour
(Glacier was three blues, Jade two greens), Solar's accent was its warning amber and Eclipse's
secondary sat next to its error colour. So secondary and accent were replaced.

| Colour    | Role                      | Where                                                                                           |
|-----------|---------------------------|-------------------------------------------------------------------------------------------------|
| Primary   | Actions and selection     | Buttons, the selected nav row, focus, switches, inputs, progress                                |
| Secondary | The agent and information | The selected tab, the agent's avatar and bubble edge, thinking dots, caret, tool chips, quote edge and list marker in markdown |
| Accent    | A highlight              | The bell badge; the headline figure of a page through `MetricTone.Accent` (Total Equity on Dashboard, Total Trades on Trades) |

Gradients: the app title and the instrument circle run primary to secondary. The flowing line shows
all three.

- Rise and fall (up/down), success, warning, error and info keep their meaning. They are never
  decoration. The bell badge was error red and is accent for that reason: an unread message is not
  an error.
- A test keeps the three brand hues of a preset at least 30° apart, and secondary and accent at
  least 25° from that preset's status and up/down colours. A highlight must not read as good or bad
  news.
- Text on a brand colour uses that tone's contrast colour, and a test keeps it at 4.5:1. That is why
  text on secondary is black.
- The label of a selected tab uses the light tone of secondary (`SecondaryLightBrush`). The main tone
  is under 4.5:1 on paper in three of the four themes.

## Kit

`Theme/Kit.axaml` merges one file per control from `Theme/Controls`. A theme there replaces the
Fluent theme of the same control, because application resources are searched first. Fluent stays as
the base of controls the kit does not cover yet.

| Control                         | Classes                                                                  |
|---------------------------------|--------------------------------------------------------------------------|
| `Button`                        | none = text, `outlined`, `contained`; colours; `small`; `icon`           |
| `TextBox`, `ComboBox`, `NumericUpDown` | 56 px, `small` = 40 px; `c:Field.Label` gives a floating label    |
| `ListBox`                       | `table` (rows with a hover bar), `plain` (rows without any state)        |
| `c:Card`, `c:Chip`, `c:Alert`   | `outlined`, `small`, colours on a chip; `filled` on an alert             |
| `TextBlock`                     | `h1` to `h6`, `subtitle1/2`, `body1/2`, `caption`, `overline`, `mono`    |
| `c:SectionHeader`               | the head of a page: `Title`, `Subtitle`, and its content on the right    |
| `c:EmptyState`                  | icon, `Title`, `Description`; `compact` inside a card                    |
| `c:MetricTile`                  | `Kind` = `Kpi`, `Delta` or `Trend`; `Tone`; `IsRolling`; `IsLoading`     |
| `c:MetricRow`                   | a line of a summary card; `last` has no rule under it                    |
| `c:Dialog`                      | a question over the page: `Title`, `IsOpen`, `Actions`, `CloseCommand`   |
| `c:Countdown`                   | the bar that runs out along the bottom of a message in the corner        |
| `TabControl`                    | `divided` draws the rule under the tabs                                  |

The theme selector tile is one shared view, `ThemeTileView`: the preset's own background, its flowing
line held still, five dots (primary, secondary, accent, rise, fall) and the label. Class `compact` is
the header's size. Its colours come from its own preset, not from the theme in use, so the four tiles
can be told apart.

Drawn by hand, in `Controls`: `Sparkline`, `RollingDigits`, `RangeBar`, `SeriesChart` (the equity
line and the bars of the Trades page) and `CandleChart`. They read their colours from the theme when
they are attached and again when the theme changes, because a drawn control cannot bind a brush for
each stroke.

Things to know:

- A templated control clips its template. A theme whose template draws outside the control (a
  shadow, a floated label) sets `ClipToBounds` to false.
- Contained buttons and filled chips are always primary coloured. The old theme painted over the
  colour, and the port keeps that.
- Icons are Material Icons as path data in `Theme/Tokens/Icons.axaml`, keyed `Icon<Name>`, taken from
  `@mui/icons-material` 6. Add one by copying its path there.
- Fonts ship in `Assets/Fonts`: Inter 3.19 and JetBrains Mono, static files. The old UI named both
  but relied on them being installed.
- A metric tile works its colours out from its tone (`MetricTile.Paint`): one tone at six strengths.
  A tile of the kind `Delta` takes its tone from the sign of `Change`, whatever `Tone` says.
- A shadow under the pointer keeps the number and order of layers of the shadow at rest
  (`MetricTile.HoverShadow`), or the transition between them jumps.
- A button inside a flyout whose `Click` handler hides the flyout must not also bind a `Command`
  through the window's or page's data context. A button raises `Click` before it runs its command,
  and a hidden flyout is cut off from its parent at once, so the command is null by then. The
  handler does the work first and hides second (`OnThemeChosen`, `OnEffortChosen`).
- Menus, select lists and tooltips are drawn inside the window (`OverlayPopups`), so shadows are not
  cut and they can animate.

## Motion

| Need                                   | Use                                                         |
|----------------------------------------|-------------------------------------------------------------|
| Hover and press                        | XAML `Transitions`, always with an easing from `Tokens/Motion.axaml` |
| A control coming in                    | `m:Enter.Kind`, or `m:Enter.Children` on a panel for a stagger |
| A spring, or a drawing that changes every frame | `FrameDriver.Run`                                  |
| Endless motion (shimmer, pulse, flow)  | `Endless`: one clock, 30 steps a second, moves controls in the compositor |
| A menu opening                         | `m:Grow.On`                                                 |

`FrameDriver.IsInstant` switches all of it off: every animation jumps to its end. Tests set it, and
so do the picture modes below.

Not the same as before: a popup has no closing animation.

### What a frame costs

Presenting a frame costs processor time whatever is drawn. Measured on a 143 Hz display, November
2026: one endless animation at the display's rate kept half a core busy in an idle window. Three
things brought that to about a tenth of a core with everything moving, and to nothing with
"Reduced motion" on:

- Endless motion steps 30 times a second (`Endless`), the background 15 times (`EffectsLayer`).
  Never start an endless animation that runs at the display's rate: no keyframe `Animation` with
  `IterationCount="Infinite"` in a style, no composition animation that repeats forever.
- `Program` asks for DirectComposition before the default WinUI composition: a frame costs about
  half with it. The default adds window acrylic and rendering at the display's rate; the app uses
  neither.
- A control that animates stops while it cannot be seen (`VisibilityWatch`), and all endless motion
  stops while the window is hidden or minimized (`Endless.IsSuspended`).

### What the look costs

Measured in November 2026 on the development flavour of the Native AOT build, window 1400 × 900
at 175 % scaling, 143 Hz, after 30 s on the Chat page. Memory is private bytes, the counter of the
gate in [[Native Rewrite Decisions]].

| State                                      | First frame | Memory   | Processor, one core |
|--------------------------------------------|-------------|----------|---------------------|
| Before the redesign                        | 314 ms      | 105 MB   | 0 %                 |
| Effects off and reduced motion             |             | 136 MB   | 0 %                 |
| Effects off                                |             | 153 MB   | 5 %                 |
| Reduced motion (glass blurs, nothing moves)|             | 185 MB   | 0 %                 |
| Everything on (the default)                | 454 ms      | 199 MB   | 13 %                |

The start gate (one second) holds. The memory gate (120 MB) does not, in any state: the blur of the
glass costs about 50 MB of off-screen layers, endless motion about 18 MB, fonts and the kit the rest.
Lowering Skia's GPU cache limit changed nothing. Whether the look is worth it is the owner's call;
"Background effects" and "Reduced motion" in Settings are the two switches.

## Glass

`Effects/BackdropBlur` is the frosted sheet under a card, the header and the sidebar. It shows the
window's background blurred, as `backdrop-filter` did. Without a Skia canvas (a headless test) it
does nothing.

It does not blur "what is on the canvas under it". That is only right in a frame that redraws the
whole window. Most frames redraw a small part (a moving line, a card under the pointer), and then
the pixels around that part are those of the frame before, with cards and text on them. Glass that
blurred them changed its look from frame to frame: lines on glass flickered, and a card flashed
around its edges when the pointer came over it.

- `Effects/GlassBackdrop` keeps one blurred picture of the background, a quarter of the window's
  size. `EffectsLayer` takes it right after it drew the background, and only in a frame that
  redraws everything. Every sheet of glass draws its part of that picture.
- Glass that lies on glass draws nothing: under it is the tint of the sheet below.
- `IsLive="True"` is the old way, blurring whatever is under it. Only the scrim of a `Dialog` uses
  it, because it must blur the page.
- While there is no picture yet (the first frames, a still picture of a page) glass falls back to
  the old way.

## Looking at it

- `TradingAgent.exe --gallery [--theme jade]` opens every control of the kit on one page. It starts
  with the colour roles: the three tones, the protected colours, the gradients and the tiles of the
  theme selector in both sizes.
- `--gallery --shot file.png` saves that page as a picture and exits.
- `--page-shots folder` opens the real app, saves a picture of each page, of the open list under the
  bell and of the open theme selector, and exits.
- `--page-shots folder --theme jade` takes those pictures in the given theme. The theme is held in
  memory for that run (`AppearanceState.OverridePreset`) and the saved one is left as it is, so the
  four themes can be compared without changing the app.

The pictures are drawn into a bitmap, so they do not need a visible window.

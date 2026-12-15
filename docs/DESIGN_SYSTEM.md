# Design system

**Design target, not screenshot evidence.** Use the brief's graphite/red-orange direction and circular focal control; no copy of a commercial utility, no raster mockup as UI, no per-game navigation. Native WPF controls own keyboard focus, automation names and state. Use restrained 1 px dividers, quiet surfaces, geometric vector icons and a Windows desktop sans-serif family (Segoe UI with readable fallback). Prefer layout and type hierarchy over a grid of cards.

| Token | Value / use |
| --- | --- |
| Window, navigation, surface | `#101114`, `#151619`, `#1B1D21` |
| Divider | `#292C31` (not the only focus or state cue) |
| Brand, hover | `#FF512F`, `#FF6947`; use sufficiently contrasting label text on filled accent |
| Primary, secondary text | `#F3F4F6`, `#A1A5AD` |
| Success, warning, error | `#39C875`, `#E9AB44`, `#E84D4D`; pair with text and icon |

## Interaction and content

- Start around 1100 x 700 DIPs; accommodate smaller windows with adaptive columns and scroll areas. Navigation: Home, Diagnostics, Tools, History, Recovery, About. Preferences near the header; quiet support affordance, never a modal funnel.
- One circular primary action with explicit Stage 1 read-only note and no tuning promise. On scan, show inventory/event/summary progress if reported, otherwise an indeterminate indicator with actual status. Offer Cancel and never imply Pause if the provider cannot pause. Use real elapsed time only when measured. Make errors, partial results, unavailable and actual zero distinct.
- Result prioritizes checked scope and findings, not fake FPS, empty charts posing as data, or a health score. Show counts with their scope; open hardware/source detail from diagnostics. Use honest empty states in history and recovery. Mark each unavailable future support method clearly, with no actionable link or wallet copy button.
- Ukrainian (`uk`), English (`en`) and Russian (`ru`) use resource keys, Windows UI language initially and a deterministic fallback; a saved manual choice overrides it. Localize units, dates and numbers, keep vendor product identity unchanged, allow longer text, and verify every visible state and count.
- Use brief purposeful transitions and stop off-screen animations/timers. Honor Windows accessibility settings where supported and allow local animation opt-out. Target smooth interaction, not a claimed frame rate. Support tab navigation, visible focus, sensible reading order, accessible status announcements without per-tick noise, and text/icon cues in high contrast.

Acceptance uses 100/125/150/200% scaling, Full HD/QHD/4K and mixed-DPI monitor moves, keyboard-only, screen reader, high contrast, locale change, reduced motion, slow provider and resize. [Microsoft WPF per-monitor DPI guidance](https://learn.microsoft.com/en-us/windows/win32/hidpi/declaring-managed-apps-dpi-aware) informs the design; actual manifest behavior and screenshots require testing.

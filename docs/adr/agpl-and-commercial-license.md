---
id: agpl-and-commercial-license
type: adr
---

# ADR-XXXX: FrameFlow is licensed AGPL-3.0-only, with a linking exception and a commercial license

## Status

**Accepted (2026-12-23).** Assign the number at merge.

Related: [ADR-0049](ADR-0049-frameflow-graph-fork-from-crossbar.md) (its licensing note),
[ADR-0051](ADR-0051-model-acquisition-strategy.md) (its rule on AGPL weights).

## Context

FrameFlow was released under PolyForm Small Business 1.0.0. That license is source-available. It charged larger
companies even for internal use, and nuget.org does not accept it as a license expression. `FrameFlow.Camera` depends on
Periphery, which is AGPL-3.0-only from version 6.

## Decisions

### Decision 1: The license is AGPL-3.0-only

Any company can use FrameFlow internally for free. Anyone who ships it in a product offers the source of the combined
work under the AGPL, or buys a commercial license.

### Decision 2: A section 7 permission covers named components

[LICENSE-EXCEPTION.md](../../LICENSE-EXCEPTION.md) lets an AGPL user combine FrameFlow with DirectML, Windows ML and the
NVIDIA runtimes, whose licenses conflict with the AGPL. The text is the same as Periphery's, because one application can
combine both libraries with any of those components. A new dependency with a conflicting license needs an entry there
first.

**Amended 2026-12-24:** the list also covers Avalonia, which `FrameFlow.Avalonia` uses. Avalonia is MIT, but its calendar
and autocomplete controls come from the Silverlight Toolkit under the Ms-PL. The FSF considers the Ms-PL incompatible with
the GPL family.

### Decision 3: A commercial license stays available

This needs one copyright holder, or a written grant from each contributor. GPL and AGPL code from other projects is still
not accepted, although the AGPL alone would allow some of it. ADR-0051's rule against bundling AGPL weights stands for
the same reason.

### Decision 4: A package that carries other people's binaries says so

Its license metadata names every license in the package. `FrameFlow.Inference.Dml` uses a license file, because
nuget.org accepts an expression only for OSI or FSF approved licenses and `DirectML.dll` has neither. The others use a
compound expression.

## Consequences

- Packages already published keep the PolyForm license.
- The additional permission has no SPDX id, so it ships as a file in each package.
- Many companies do not allow AGPL dependencies. They need the commercial license.

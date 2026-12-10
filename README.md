# ECG Calipers

<img src="tools/icon/icon-256.png" width="96" align="right" alt="">

A transparent, always-on-top caliper overlay for Windows. Open it over a MUSE tracing or a PDF and it
measures the ECG grid underneath, calibrates itself and drops a caliper ready to use, with no dialogs.
Press **Q** for an RR and a QT caliper with a live QTc panel (Bazett headline, the other three alongside).

## Download and run (no setup)

1. Download **[EcgCalipers.exe](https://github.com/atulkj/ecg-calipers/releases/latest/download/EcgCalipers.exe)**: the latest build, made automatically on every change.
2. Double-click it. No installer, no admin rights, nothing else to install. To remove it, delete the file.
   To pin it: first move it somewhere permanent (e.g. a `Documents\ECG Calipers` folder), run it, then right-click
   its taskbar icon → **Pin to taskbar**. For updates, replace the file in that same folder and the pin keeps working.
3. If Windows says *Windows protected your PC*, click **More info → Run anyway** (the app isn't code-signed yet).
4. Open an ECG in MUSE or a PDF, drag the overlay over it, and check that the blue edge ticks sit on the heavy grid lines.
   Press **Q** for QTc, **F1** for all shortcuts, **Ctrl+Alt+E** to show or hide it.

Building it yourself (below) is only needed if you want to change the code.

Version 0.2, for local testing.

---

## 1. Build it yourself (optional)

1. Install the **.NET 10 SDK** from <https://dotnet.microsoft.com/download/dotnet/10.0>.
   No admin rights? The per-user `dotnet-install.ps1` script works too.
2. Unzip this folder and double-click **`build.cmd`**.
   It runs the tests first, then builds the app. Any screenshots you put in `samples/` are tested too (see section 4).
3. The result is a single file: **`publish\EcgCalipers.exe`** (large, because .NET is bundled inside it).
   Copy it anywhere and double-click. No installer, no admin rights, no .NET needed on that machine.

The build downloads Windows runtime packages from nuget.org, so a hospital network may block it.
Building on a home PC and copying the `.exe` across is the simplest route. Because the `.exe` is unsigned,
SmartScreen may warn on first launch (*More info → Run anyway*), and some hospital IT policies block unsigned apps entirely.

Prefer Visual Studio? Open `EcgCalipers.sln`, set **EcgCalipers.App** as the startup project and press F5.

## 2. Using it

| Key | Does |
|---|---|
| **T** / **A** | add a time / amplitude caliper |
| **Q** | clears the screen and places RR + QT calipers on the trace, with a live QTc panel; **Q** again removes them |
| **I** | full interval set: PR, QRS, QT and RR calipers placed on the trace; **I** again removes them |
| **P** | copy a picture of the tracing with the calipers on it |
| **1–9** | beats spanned by the RR caliper (mean RR for irregular rhythms) |
| **M** | march-out on the selected caliper |
| **C** or **Ctrl+C** | copy, e.g. `HR 71, RR 850, PR 160, QRS 92, QT 340, QTcB 369 msec` |
| **R** | re-detect the grid (and return to automatic calibration) |
| **K** | manual calibration with the selected caliper (1000 msec / 200 msec / custom, as in EP Calipers) |
| Arrows | nudge (Shift ×10, Ctrl ×¼). Click a bar first to move just that bar |
| Tab / Delete / Esc | next caliper / remove / deselect |
| Right-click a caliper | **March out** or **Delete** |
| **Ctrl+Alt+E** | show or hide the overlay from any app |
| F1 | shortcuts |

- **Automatic placement.** The first caliper lands on an RR interval, and Q and I put their calipers on a beat near the
  middle of the window (the rhythm strip when it's in view). These are starting positions, not measurements: at normal
  zoom one pixel is about 10 msec, and P-wave and T-wave ends are judgement calls. Check each caliper and nudge it.
  Nothing snaps while you drag. If a wave can't be found, that caliper goes to a default and the app says so.
- Drag bars to resize; drag the crossbar or label to move. Drag the window by its toolbar; resize from any edge.
- **Blue ticks** on the window edges mark the heavy grid lines it found. If they sit on the heavy lines, calibration is right.
- The toolbar shows the calibration in EP Calipers' terms, e.g. `Auto: 147 pts = 1000 msec ✓ grid locked`.
- It re-measures when you move or resize the window, and every 1.5 s watches for a zoom change underneath.
  A manual calibration is never overwritten until you press R.
- When it isn't confident, it says so and leaves you a caliper for manual calibration (K). It never guesses.
- **Grid lost:** if the grid disappears from under the window (you scroll to another page, or something covers the ECG),
  every reading is flagged with a `?` and an amber label, the QTc panel blanks, and copying is blocked until the grid is
  found again or you calibrate manually.
- **Speed and gain check:** when a standardisation pulse is in view, the app compares it with the ⚙ paper settings.
  `✓ pulse` in the toolbar means they agree. If the pulse looks like 50 mm/s or a different gain, it warns you;
  it never changes the calibration by itself.
- ⚙ menu: paper speed (25/50 mm/s), gain (5/10/20 mm/mV), headline formula, tick marks, zoom watching.
- The calipers are hidden from screenshots and screen sharing by default, which lets the app measure without flicker.
  To capture calipers for teaching, untick ⚙ → *Hide calipers from screenshots*; zoom watching pauses while it's off.
- If anything goes wrong, full error details are saved to `%LOCALAPPDATA%\EcgCalipers\error.log`
  (technical details only, no patient data). Send that file and the problem can be diagnosed directly.

## 3. First-run checklist (please check these; they could only be verified on Windows)

1. Open over a MUSE tracing: does a calibrated caliper appear within a second, with ticks on the heavy lines?
2. Compare with EP Calipers on the same tracing: is the `pts = 1000 msec` figure within about 1% of yours?
3. Zoom MUSE or the PDF in or out: does it say *Zoom changed: recalibrated* within a couple of seconds?
4. Move the window onto a second monitor with different scaling, if you have one: does the figure update and stay correct?
5. Press **Ctrl+Shift+D**, then paste into Paint: you should see the tracing **without** the calipers or toolbar.
   (This is what the detector saw. If the overlay appears in it, tell me: the screen-capture exclusion didn't work on your Windows build.)
6. Try it through Citrix or remote desktop if you ever read that way.

## 4. Testing the detector on your own screenshots

The `samples/` folder is git-ignored, so tracings stay on your machine. Name each image with its expected value
(e.g. `sample1_pink_94.5.png`) and `build.cmd` checks them on every build.


Put de-identified screenshots in a folder, each named with your EP Calipers calibration as the last number
(points per 1000 msec), e.g. `muse_zoom2_147.png`. Then:

```
bench.cmd C:\path\to\folder --scale 1.25
```

`--scale` is your Windows display scaling (Settings → Display → Scale: 125% → 1.25), because screenshots are
in physical pixels while EP Calipers reports points. `--verbose` shows what it decided on each axis.
A file passes when it is confident and within 1%.

**Results so far.** Four sample tracings (one pink MUSE grid, three grey PDF grids) all pass at 0.01% error.
I also made 48 variants of them and checked those: zoom from 80% to 300%, small windows over part of the tracing,
and Citrix-style JPEG compression plus blur. 45 of the 48 pass, with a worst error of 0.18%.
The three that don't pass are the most degraded cases (a 250×180 px window, and two grey tracings JPEG-compressed
to quality 40 at your smallest zoom); there it reports low confidence and asks for manual calibration.
**No image produced a wrong answer at passing confidence**, and blank, noise, UI-like and trace-only images are all rejected.

## 5. How it works

The grid detector (`src/EcgCalipers.Core/GridDetector.cs`) is plain C# with no OpenCV, which keeps the app one small `.exe`:

1. Score each pixel for "grid-ness": colour saturation for red, pink or green grids, or darkness against the paper for grey PDFs.
   The black trace scores zero.
2. Sum the score down each column and along each row, giving a 1D signal with a peak at every grid line.
3. Autocorrelation gives the repeat period. It then decides whether that period is the 1 mm or the 5 mm box from the 5:1 heavy/fine pattern,
   which takes three independent tests that must agree. Mixed evidence is treated as *ambiguous*, which falls back to manual.
4. It fits a straight line through every heavy line's position. The slope is the large-box spacing, averaged across the whole window,
   which is why it's more precise than placing two caliper bars by hand.
5. The horizontal and vertical spacing must agree, because the grid is square.

One large box = 200 msec and 0.5 mV at standard settings, so `pts per 1000 msec = 5 × large box`.

```
src/EcgCalipers.Core     grid detector, pulse check, beat finder, calibration, caliper model, QTc maths (no Windows dependencies)
src/EcgCalipers.App      the WPF overlay: OverlayWindow, CaliperLayer, QtcPanel, CalibrationDialog, ScreenCapture
tests/EcgCalipers.Tests  51 tests on QTc formulas, calibration, synthetic grids (incl. MUSE-style dotted) and the pulse check, plus any images in samples/
tools/EcgCalipers.Bench  runs the detector over a folder of screenshots
samples/                 your own test tracings, kept local: git-ignored so they never reach GitHub
```

QTc formulas (RR in seconds): Bazett QT/√RR · Fridericia QT/∛RR · Framingham QT + 154(1 − RR) · Hodges QT + 1.75(HR − 60).

## 6. Privacy

Screen captures live in memory only and are discarded after measuring. Nothing is written to disk except
`%APPDATA%\EcgCalipers\settings.json` (window position and preferences) and, after an error,
`%LOCALAPPDATA%\EcgCalipers\error.log` (stack trace and memory figures). No network access.
Ctrl+Shift+D copies the detector's view to the clipboard only when you ask; it may contain patient details.

## 7. Not done yet / known limits

- Automatic placement has been checked on four real tracings and on synthetic ones, not across the range of rhythms and
  morphologies you will meet. Expect it to struggle with low-amplitude leads, wide or bizarre QRS complexes, flat T waves
  and AF; the calipers are always yours to move.
- The speed and gain check needs a standardisation pulse inside the window, and assumes the usual pulse (200 msec wide,
  1 mV tall). With no pulse in view there is no check: set 50 mm/s or other gains in ⚙.
- Every build runs a self-test on a real Windows machine (`EcgCalipers.exe --selftest`): it opens a synthetic MUSE-style
  ECG, puts the overlay over it and checks calibration, see-through drawing, capture exclusion, zoom recalibration,
  the speed warning, the grid-lost flag, the menus, memory and handle stability, and responsiveness. The download link only updates when that passes.
- Early builds could crash with "Insufficient memory": a loop in the grid detector never ended on some small grids
  and used up all memory. It is fixed, and the tests now sweep hundreds of grid sizes to prove every detection finishes.

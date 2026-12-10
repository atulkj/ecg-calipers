"""ECG Calipers app icon: blue tile, amber caliper (two bars + crossbar), white ECG beat between the bars.
Each size is drawn separately at 8x with geometry snapped to that size's pixel grid, then box-downsampled,
so small sizes stay crisp."""
from PIL import Image, ImageDraw
import sys

SS = 8
BLUE_TOP, BLUE_BOT = (33, 150, 243), (13, 71, 161)
AMBER = (255, 202, 40)
WHITE = (255, 255, 255)

def snap(v, s):            # unit coord -> supersampled px, on the target pixel grid
    return round(v * s) * SS

def render(s):
    S = s * SS
    im = Image.new('RGBA', (S, S), (0, 0, 0, 0))
    # tile with vertical gradient
    margin = max(0, round(s * 0.04))
    r = round(s * 0.22) * SS
    mask = Image.new('L', (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((margin*SS, margin*SS, S - margin*SS - 1, S - margin*SS - 1), r, fill=255)
    grad = Image.new('RGBA', (S, S))
    gd = ImageDraw.Draw(grad)
    for y in range(S):
        t = y / (S - 1)
        gd.line([(0, y), (S, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(BLUE_TOP, BLUE_BOT)) + (255,))
    im.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(im)

    # faint ECG-paper grid on larger sizes, blended onto the tile only
    if s >= 48:
        grid = Image.new('RGBA', (S, S), (0, 0, 0, 0))
        g = ImageDraw.Draw(grid)
        step = s / 10
        for i in range(1, 10):
            p = round(i * step) * SS
            col = (255, 255, 255, 40 if i % 5 == 0 else 20)
            g.line([(p, 0), (p, S)], fill=col, width=SS)
            g.line([(0, p), (S, p)], fill=col, width=SS)
        from PIL import ImageChops
        grid.putalpha(ImageChops.multiply(grid.getchannel('A'), mask))
        im.alpha_composite(grid)
        d = ImageDraw.Draw(im)

    # line weights (target pixels)
    bar_w = 1 if s <= 20 else 2 if s <= 48 else round(s * 0.045)
    trace_w = 1 if s <= 32 else 2 if s <= 64 else round(s * 0.03)

    # ECG beat: baseline, P, QRS spike, T
    base = 0.64
    pts = [(0.10, base), (0.30, base), (0.34, base - 0.05), (0.38, base), (0.44, base),
           (0.47, base + 0.06), (0.52, 0.20), (0.57, base + 0.12), (0.61, base),
           (0.66, base), (0.72, base - 0.10), (0.78, base), (0.90, base)]
    if s <= 40:  # small sizes: a narrow, near-vertical QRS stays crisp; wide diagonals blur into grey
        px = 1 / s
        pts = [(0.10, base), (0.46, base), (0.46 + px, 0.20), (0.46 + 2 * px, base + 0.14),
               (0.46 + 3 * px, base)]
        if s >= 24:  # room for a T wave
            pts += [(0.64, base), (0.68, base - 0.08), (0.72, base)]
        pts += [(0.90, base)]
    poly = [(snap(x, s) + SS // 2, snap(y, s) + SS // 2) for x, y in pts]
    d.line(poly, fill=WHITE + (255,), width=trace_w * SS, joint='curve')

    # caliper: two bars and a crossbar (amber)
    x1, x2 = (0.22, 0.78) if s > 20 else (0.19, 0.81)
    top, bot, cross = (0.17, 0.84, 0.27) if s > 20 else (0.16, 0.84, 0.25)
    bw = bar_w * SS
    for x in (x1, x2):
        X = snap(x, s)
        d.rectangle((X, snap(top, s), X + bw - 1, snap(bot, s) - 1), fill=AMBER + (255,))
    Y = snap(cross, s)
    d.rectangle((snap(x1, s), Y, snap(x2, s) + bw - 1, Y + bw - 1), fill=AMBER + (255,))

    return im.resize((s, s), Image.BOX)

sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
imgs = {s: render(s) for s in sizes}
out = sys.argv[1]
imgs[256].save(out, format='ICO', sizes=[(s, s) for s in sizes], append_images=[imgs[s] for s in sizes if s != 256])
imgs[256].save(out.replace('.ico', '_256.png'))

# preview: each size at 1x on a dark taskbar colour, plus 6x zoom of small sizes
bg = (32, 32, 32, 255)
W = sum(sizes) + 12 * len(sizes) + 12
prev = Image.new('RGBA', (max(W, 16*6+24*6+32*6+48*6+70), 300 + 300), bg)
x = 12
for s in sizes:
    prev.alpha_composite(imgs[s], (x, 580 - s)); x += s + 12
zx = 12
for s in (16, 24, 32, 48):
    z = imgs[s].resize((s * 6, s * 6), Image.NEAREST)
    prev.alpha_composite(z, (zx, 6)); zx += s * 6 + 16
prev.save(out.replace('.ico', '_preview.png'))
print('ok')

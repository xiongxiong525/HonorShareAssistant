from PIL import Image, ImageDraw, ImageFilter


def render(size):
    # Draw at 4x for antialiasing, then downsample.
    S = size * 4
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    # Gradient blue background with rounded corners.
    gradient = Image.new("RGB", (S, S))
    gd = ImageDraw.Draw(gradient)
    for y in range(S):
        k = y / max(1, S - 1)
        gd.line([(0, y), (S, y)], fill=(int(41 + 40 * k), int(109 + 38 * k), 255))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, S - 1, S - 1), radius=int(S * 0.23), fill=255)
    img.paste(gradient, mask=mask)

    d = ImageDraw.Draw(img)
    white = (255, 255, 255, 255)
    w = max(2, int(S * 0.068))
    # Top arrow pointing right.
    y1 = int(S * 0.39)
    x1, x2 = int(S * 0.22), int(S * 0.76)
    d.line([(x1, y1), (x2 - int(S * 0.06), y1)], fill=white, width=w)
    d.polygon([(x2, y1), (x2 - int(S * 0.15), y1 - int(S * 0.105)), (x2 - int(S * 0.15), y1 + int(S * 0.105))], fill=white)
    # Bottom arrow pointing left.
    y2 = int(S * 0.61)
    d.line([(x1 + int(S * 0.06), y2), (x2, y2)], fill=white, width=w)
    d.polygon([(x1, y2), (x1 + int(S * 0.15), y2 - int(S * 0.105)), (x1 + int(S * 0.15), y2 + int(S * 0.105))], fill=white)
    return img.resize((size, size), Image.Resampling.LANCZOS)


img = render(256)
img.save("app.ico", format="ICO", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
img.save("app-icon.png")

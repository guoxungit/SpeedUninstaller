# -*- coding: utf-8 -*-
# 生成"极速卸载"图标：渐变底板 + 白色垃圾桶 + 青色闪电（和 OCR 图标同风格）
from PIL import Image, ImageDraw, ImageFilter

S = 1024

# 背板：靛蓝->亮蓝渐变圆角方块
top = (79, 70, 229)
bot = (37, 99, 235)
grad = Image.new("RGBA", (S, S))
gd = ImageDraw.Draw(grad)
for y in range(S):
    t = y / (S - 1)
    c = tuple(int(top[i] + (bot[i] - top[i]) * t) for i in range(3)) + (255,)
    gd.line([(0, y), (S, y)], fill=c)

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
mask = Image.new("L", (S, S), 0)
md = ImageDraw.Draw(mask)
md.rounded_rectangle([0, 0, S - 1, S - 1], radius=200, fill=255)
img = Image.composite(grad, img, mask)

d = ImageDraw.Draw(img)

# 垃圾桶：提手 + 桶盖 + 桶身（白色）
d.rounded_rectangle([450, 200, 574, 290], radius=22, fill=(255, 255, 255, 255))   # 提手
d.rounded_rectangle([296, 274, 728, 350], radius=26, fill=(255, 255, 255, 255))   # 桶盖
d.rounded_rectangle([336, 366, 688, 856], radius=38, fill=(255, 255, 255, 255))   # 桶身

# 青色闪电（在桶身上）
bolt = [(558, 428), (448, 646), (530, 646), (462, 806), (656, 560), (564, 560), (636, 428)]
d.polygon(bolt, fill=(34, 211, 238, 255))

out = r"E:\极速卸载\app.ico"
base = img.resize((256, 256), Image.LANCZOS)
base.save(out, sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)])
base.convert("RGB").save(r"E:\极速卸载\icon_preview.png")
print("icon saved")

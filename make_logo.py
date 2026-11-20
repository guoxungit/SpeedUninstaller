# -*- coding: utf-8 -*-
# "极速卸载" Logo：卡通小人推着倾斜的垃圾桶跑（动势线+删除角标）
from PIL import Image, ImageDraw, ImageFilter

S = 1024

# 品牌渐变圆角底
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

W = (255, 255, 255, 255)      # 小人白色
CY = (34, 211, 238, 255)      # 青色点缀
BG = (58, 62, 175, 255)       # 深底色（眼睛/嘴）
RD = (255, 59, 48, 255)       # 红角标

d = ImageDraw.Draw(img)

def capsule(p1, p2, w, fill):
    """圆头粗线（四肢）"""
    d.line([p1, p2], fill=fill, width=w)
    r = w // 2
    d.ellipse([p1[0]-r, p1[1]-r, p1[0]+r, p1[1]+r], fill=fill)
    d.ellipse([p2[0]-r, p2[1]-r, p2[0]+r, p2[1]+r], fill=fill)

# --- 垃圾桶（单独图层，旋转出被推着跑的倾斜感）---
bin_layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
bd = ImageDraw.Draw(bin_layer)
bd.rounded_rectangle([620, 400, 860, 800], radius=34, fill=W)      # 桶身
bd.rounded_rectangle([590, 340, 890, 400], radius=22, fill=W)      # 桶盖
bd.rounded_rectangle([700, 280, 780, 350], radius=18, fill=W)      # 提手
for gx in (690, 760):                                              # 桶身竖条纹
    bd.rounded_rectangle([gx - 9, 450, gx + 9, 760], radius=9, fill=(58, 62, 175, 90))
# 红色删除角标（右上）
bd.ellipse([810, 330, 900, 420], fill=RD)
bd.line([(838, 358), (872, 392)], fill=W, width=14)
bd.line([(872, 358), (838, 392)], fill=W, width=14)
bin_layer = bin_layer.rotate(14, center=(740, 570), resample=Image.BICUBIC)
img = Image.alpha_composite(img, bin_layer)
d = ImageDraw.Draw(img)

# --- 卡通小人（左侧，向右跑推桶）---
d.ellipse([222, 350, 378, 506], fill=W)                            # 头
d.ellipse([272, 402, 290, 420], fill=BG)                           # 左眼
d.ellipse([312, 402, 330, 420], fill=BG)                           # 右眼
d.arc([268, 418, 334, 462], start=25, end=155, fill=BG, width=9)   # 笑脸
d.rounded_rectangle([262, 512, 352, 668], radius=42, fill=W)       # 身体
capsule((338, 540), (600, 585), 40, W)                             # 右臂推向垃圾桶
capsule((272, 548), (205, 610), 38, W)                             # 左臂向后摆
capsule((292, 655), (245, 775), 40, W)                             # 左腿
capsule((330, 655), (410, 760), 40, W)                             # 右腿
d.rounded_rectangle([225, 770, 300, 806], radius=14, fill=CY)      # 左脚（青色）
d.rounded_rectangle([390, 755, 465, 791], radius=14, fill=CY)      # 右脚（青色）

# --- 动势线（小人身后）---
for y0 in (420, 500, 580):
    d.rounded_rectangle([90, y0, 200, y0 + 18], radius=9, fill=CY)

# --- 垃圾桶上方两粒"清洁火花"---
d.ellipse([640, 210, 676, 246], fill=CY)
d.ellipse([760, 170, 788, 198], fill=W)

img.convert("RGB").save(r"E:\极速卸载\logo.png")
print("logo saved")

from PIL import Image, ImageDraw, ImageFont
import os

S = 256
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)
# 圆角矩形底：深蓝（Photoshop 风格 #001E36）
d.rounded_rectangle([8, 8, S-8, S-8], radius=44, fill=(0, 30, 54, 255))
# 内描边
d.rounded_rectangle([8, 8, S-8, S-8], radius=44, outline=(49, 168, 255, 255), width=6)
# "Ps" 字样
font = ImageFont.truetype(r"C:\Windows\Fonts\arialbd.ttf", 128)
bbox = d.textbbox((0, 0), "Ps", font=font)
tw, th = bbox[2]-bbox[0], bbox[3]-bbox[1]
d.text(((S-tw)/2 - bbox[0], (S-th)/2 - bbox[1] - 6), "Ps", font=font, fill=(49, 168, 255, 255))
out = r"C:\Users\Darling\Desktop\Deep\2\JiyuBox\src\JiyuBox.App\ps.ico"
img.save(out, format="ICO", sizes=[(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)])
print("wrote", out, os.path.getsize(out))
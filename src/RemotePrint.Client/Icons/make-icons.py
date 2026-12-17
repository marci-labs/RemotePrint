"""生成客户端的图标：通知区域用的两枚（已连接、未连接），已连接的那一枚同时是程序图标。

需要 Pillow。在本文件所在目录运行：python make-icons.py
图案在一套 16 格的坐标里定义，每个尺寸先按 16 倍放大绘制，再缩小，小尺寸的边缘才干净。
"""

import io
import struct
from pathlib import Path

from PIL import Image, ImageDraw

HERE = Path(__file__).parent
SIZES = (16, 20, 24, 32, 40, 48, 64, 256)
SCALE = 16

PAPER = (248, 250, 252, 255)
PAPER_EDGE = (148, 163, 184, 255)
BODY = (47, 111, 214, 255)
BODY_DARK = (29, 78, 168, 255)
INK = (71, 85, 105, 255)
CONNECTED = (34, 177, 76, 255)
DISCONNECTED = (229, 52, 46, 255)
RING = (255, 255, 255, 255)


def grid(value):
    return round(value * SCALE)


def draw(light):
    """在 256 × 256（16 格 × 16 倍）上画出图案；light 是右下角指示灯的颜色。"""
    image = Image.new("RGBA", (grid(16), grid(16)), (0, 0, 0, 0))
    d = ImageDraw.Draw(image)
    # 进纸：打印机上面露出的那张纸
    d.rounded_rectangle([grid(4), grid(0.8), grid(12), grid(6.5)], radius=grid(0.6), fill=PAPER, outline=PAPER_EDGE, width=grid(0.35))
    d.rectangle([grid(5.2), grid(2.3), grid(10.8), grid(2.8)], fill=INK)
    d.rectangle([grid(5.2), grid(3.8), grid(9.4), grid(4.3)], fill=INK)
    # 机身
    d.rounded_rectangle([grid(0.8), grid(5.2), grid(15.2), grid(11.4)], radius=grid(1.5), fill=BODY)
    d.rectangle([grid(0.8), grid(10.2), grid(15.2), grid(11.0)], fill=BODY_DARK)
    # 出纸
    d.rounded_rectangle([grid(4), grid(10.4), grid(12), grid(15.3)], radius=grid(0.5), fill=PAPER, outline=PAPER_EDGE, width=grid(0.35))
    # 机身左上的一小块高光，小尺寸下机身不至于是一整块深色
    d.rounded_rectangle([grid(2), grid(6.2), grid(3.6), grid(7)], radius=grid(0.4), fill=(255, 255, 255, 90))
    # 右下角的指示灯：白色的一圈把它和机身、出纸分开
    d.ellipse([grid(8.3), grid(8.3), grid(15.7), grid(15.7)], fill=RING)
    d.ellipse([grid(9.3), grid(9.3), grid(14.7), grid(14.7)], fill=light)
    return image


def frame(image, size):
    return image.resize((size, size), Image.LANCZOS)


def write_ico(path, image):
    """把各个尺寸的 PNG 装进 .ico 文件（Windows Vista 起各个尺寸都可以是 PNG）。"""
    frames = []
    for size in SIZES:
        buffer = io.BytesIO()
        frame(image, size).save(buffer, format="PNG")
        frames.append((size, buffer.getvalue()))
    entries = b""
    data = b""
    offset = 6 + 16 * len(frames)
    for size, blob in frames:
        entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
        data += blob
    path.write_bytes(struct.pack("<HHH", 0, 1, len(frames)) + entries + data)


def main():
    write_ico(HERE / "tray-connected.ico", draw(CONNECTED))
    write_ico(HERE / "tray-disconnected.ico", draw(DISCONNECTED))
    print("written:", ", ".join(sorted(p.name for p in HERE.glob("*.ico"))))


if __name__ == "__main__":
    main()

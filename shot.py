# -*- coding: utf-8 -*-
# 精确截图：PrintWindow 抓窗口内容（被遮挡也能截）
import ctypes
import ctypes.wintypes as wt

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
DWMWA_EXTENDED_FRAME_BOUNDS = 9

hwnd = user32.FindWindowW(None, "极速卸载")
if hwnd == 0:
    hwnd = user32.FindWindowW(None, "启动项管理 - 极速卸载")
if hwnd == 0:
    print("WINDOW-NOT-FOUND")
else:
    rect = wt.RECT()
    ctypes.windll.dwmapi.DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, ctypes.byref(rect), ctypes.sizeof(rect))
    l, t, r, b = rect.left, rect.top, rect.right, rect.bottom
    w, h = r - l, b - t
    print("RECT", l, t, r, b, "size", w, h)

    user32.ShowWindow(hwnd, 9)  # SW_RESTORE
    import time
    time.sleep(0.3)

    hdc = user32.GetWindowDC(hwnd)
    memdc = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(memdc, bmp)
    PW_RENDERFULLCONTENT = 2
    ok = user32.PrintWindow(hwnd, memdc, PW_RENDERFULLCONTENT)

    # 读取位图像素
    class BMIH(ctypes.Structure):
        _fields_ = [("biSize", ctypes.c_uint32), ("biWidth", ctypes.c_int32), ("biHeight", ctypes.c_int32),
                    ("biPlanes", ctypes.c_uint16), ("biBitCount", ctypes.c_uint16), ("biCompression", ctypes.c_uint32),
                    ("biSizeImage", ctypes.c_uint32), ("biXPelsPerMeter", ctypes.c_int32), ("biYPelsPerMeter", ctypes.c_int32),
                    ("biClrUsed", ctypes.c_uint32), ("biClrImportant", ctypes.c_uint32)]

    bmi = BMIH()
    bmi.biSize = ctypes.sizeof(BMIH)
    bmi.biWidth = w
    bmi.biHeight = -h  # 自上而下
    bmi.biPlanes = 1
    bmi.biBitCount = 32
    bmi.biCompression = 0  # BI_RGB
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(memdc, bmp, 0, h, buf, ctypes.byref(bmi), 0)

    from PIL import Image
    img = Image.frombuffer("RGBA", (w, h), buf.raw, "raw", "BGRA", 0, 1)
    img = img.convert("RGB")
    img.save(r"E:\极速卸载\ui_v2_window.png")
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(memdc)
    user32.ReleaseDC(hwnd, hdc)
    print("SAVED pw=" + str(ok))

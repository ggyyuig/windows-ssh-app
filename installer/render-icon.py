"""Render the Android-inspired terminal mark into a Windows icon."""
from pathlib import Path
import io, struct
from PIL import Image, ImageDraw

def render(size):
    # 4x supersampling preserves curves and keeps the underscore legible at 16 px.
    out = size * 4
    im = Image.new("RGBA", (out, out))
    d = ImageDraw.Draw(im)
    scale = out / 64
    def box(coords):
        return tuple(round(x * scale) for x in coords)
    d.rounded_rectangle(box((2,2,62,62)), radius=round(13*scale), fill="#40506a")
    d.rounded_rectangle(box((4,4,60,60)), radius=round(11*scale), fill="#0d1117")
    for pts, color in [(((18,22),(30,32),(18,42)), "#e6edf3"), (((36,42),(47,42)), "#58a6ff")]:
        width = round(5.5*scale)
        path = [box(pt) for pt in pts]
        d.line(path, fill=color, width=width, joint="curve")
        for x,y in path:
            d.ellipse((x-width/2,y-width/2,x+width/2,y+width/2), fill=color)
    return im.resize((size,size), Image.Resampling.LANCZOS)

def ico_frame(im):
    w,h = im.size
    if w==256:
        stream=io.BytesIO()
        im.save(stream,format="PNG")
        return stream.getvalue()
    flipped = im.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    mask_stride=((w+31)//32)*4
    mask=bytearray(mask_stride*h)
    for y in range(h):
        for x in range(w):
            if flipped.getpixel((x,y))[3]==0:
                mask[y*mask_stride+x//8] |= 1 << (7-x%8)
    pixels=flipped.tobytes("raw","BGRA")
    return struct.pack("<IiiHHIIiiII",40,w,h*2,1,32,0,len(pixels)+len(mask),0,0,0,0)+pixels+mask

if __name__=="__main__":
    assets=Path(__file__).resolve().parents[1]/"Assets"
    sizes=(16,20,24,32,40,48,64,96,128,256)
    frames=[ico_frame(render(n)) for n in sizes]
    offset=6+16*len(sizes)
    with (assets/"SSHDesk.ico").open("wb") as f:
        f.write(struct.pack("<HHH",0,1,len(sizes)))
        for n,b in zip(sizes,frames):
            f.write(struct.pack("<BBBBHHII",n%256,n%256,0,0,1,32,len(b),offset))
            offset+=len(b)
        for frame in frames:
            f.write(frame)

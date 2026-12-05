"""Bounded, read-only previews suitable for background workers."""
import io
from pathlib import Path

from core import regular, signature

TEXT_TYPES = {'txt','md','csv','tsv','json','yaml','yml','toml','ini','log','py','js','ts','css','html','xml','tex','typ','c','cpp','h','java','rs','go','sql'}
IMAGE_TYPES = {'png','jpg','jpeg','webp','gif','bmp','tif','tiff','ico'}
TEXT_LIMIT = 128 * 1024


def preview_file(path):
    path = Path(path)
    if not regular(path):
        raise ValueError('文件包含链接或已经不可用，请刷新资料库。')
    before = signature(path)
    suffix = path.suffix.lstrip('.').casefold()
    result = {'kind':'properties','signature':before,'path':str(path),'note':'此格式可用系统默认程序打开。'}
    if suffix in TEXT_TYPES:
        with path.open('rb') as stream:
            data = stream.read(TEXT_LIMIT+1)
        truncated = len(data)>TEXT_LIMIT
        data = data[:TEXT_LIMIT]
        if data.startswith((b'\xff\xfe',b'\xfe\xff')):
            text = data.decode('utf-16',errors='replace')
        elif b'\x00' in data:
            result['note'] = '文件包含二进制内容，请使用默认程序打开。'
            text = None
        else:
            try:
                text = data.decode('utf-8-sig')
            except UnicodeDecodeError:
                text = data.decode('gb18030',errors='replace')
        if text is not None:
            result.update(kind='text',text=text,note='仅展示前 128 KB。' if truncated else '文本预览；原文件未修改。')
    elif suffix in IMAGE_TYPES:
        if before[0] > 128*1024*1024:
            result['note']='图片文件过大，请使用默认程序查看。'
        else:
            from PIL import Image, ImageOps
            with Image.open(path) as image:
                if image.width*image.height>32_000_000:
                    result['note']='图片像素过多，请使用默认程序查看。'
                else:
                    original = image.size
                    image = ImageOps.exif_transpose(image)
                    image.thumbnail((1200,900))
                    output = io.BytesIO()
                    image.convert('RGBA').save(output,format='PNG')
                    result.update(kind='image',image=output.getvalue(),note=f'{original[0]} × {original[1]} 像素')
    if signature(path)!=before:
        raise ValueError('读取过程中文件发生变化，请重新选择。')
    return result

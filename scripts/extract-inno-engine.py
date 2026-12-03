"""Extract the PE that Inno Setup 6's SetupLdr starts as <installer>.tmp.

This image is not in the installer's [Files] archive. See Projects/SetupLdr.dpr
in https://github.com/jrsoftware/issrc/tree/is-6_7_1 for the loader format.
"""

import ctypes
import lzma
from pathlib import Path
import struct
import sys
import zlib


def loader_table(installer):
    # Read RT_RCDATA/11111 as data. Do not search the payload for a magic string.
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)

    def handle(func, *args):
        func.restype = ctypes.c_void_p
        result = func(*args)
        if not result:
            raise ctypes.WinError(ctypes.get_last_error())
        return ctypes.c_void_p(result)

    module = handle(kernel.LoadLibraryExW, str(installer.resolve()), None, 2)  # LOAD_LIBRARY_AS_DATAFILE
    try:
        resource = handle(kernel.FindResourceW, module, 11111, 10)
        if kernel.SizeofResource(module, resource) != 64:
            raise ValueError("Unsupported Inno Setup loader table size")
        data = handle(kernel.LoadResource, module, resource)
        return ctypes.string_at(handle(kernel.LockResource, data), 64)
    finally:
        kernel.FreeLibrary(module)


def extract_engine(installer, destination):
    # Inno Setup's Shared.Struct.pas (TSetupLdrOffsetTable v2) and
    # SetupLdr.dpr: one LZMA1 block with a header CRC and CRC-prefixed 4 KiB chunks.
    table = loader_table(installer)
    magic, version, _, offset, size, crc = struct.unpack_from("<12sIQQII", table)
    if (magic != b"rDlPtS\xcd\xe6\xd7{\x0b*" or version != 2
            or zlib.crc32(table[:-4]) != struct.unpack_from("<I", table, 60)[0]):
        raise ValueError("Invalid or unsupported Inno Setup loader table")
    limit = 64 * 1024 * 1024
    with installer.open("rb") as source:
        source.seek(offset)
        header_crc, = struct.unpack("<I", source.read(4))
        header = source.read(9)
        stored, compressed = struct.unpack("<QB", header)
        if (zlib.crc32(header) != header_crc or compressed != 1
                or not 0 < size <= limit or not 0 < stored <= limit):
            raise ValueError("Invalid or unsupported setup engine block")
        stream = bytearray()
        while stored:
            chunk = source.read(min(stored, 4100))
            if len(chunk) <= 4 or zlib.crc32(chunk[4:]) != struct.unpack_from("<I", chunk)[0]:
                raise ValueError("Invalid setup engine chunk")
            stream.extend(chunk[4:])
            stored -= len(chunk)

    prop, dictionary = struct.unpack_from("<BI", stream)
    if dictionary > limit:
        raise ValueError("Invalid setup engine dictionary size")
    decoder = lzma.LZMADecompressor(format=lzma.FORMAT_RAW, filters=[{
        "id": lzma.FILTER_LZMA1, "dict_size": dictionary,
        "lc": prop % 9, "lp": prop // 9 % 5, "pb": prop // 45,
    }])
    image = bytearray(decoder.decompress(stream[5:], max_length=size))

    # Undo Inno's CALL/JMP address transform before checking the loader's engine CRC.
    i = 0
    while i < len(image) - 4:
        if image[i] not in (0xE8, 0xE9):
            i += 1
            continue
        if image[i + 4] in (0, 0xFF):
            relative = (int.from_bytes(image[i + 1:i + 4], "little") - (i + 5)) & 0xFFFFFF
            image[i + 1:i + 4] = relative.to_bytes(3, "little")
            if relative & 0x800000:
                image[i + 4] ^= 0xFF
        i += 5
    if len(image) != size or image[:2] != b"MZ" or zlib.crc32(image) != crc:
        raise ValueError("Extracted PE does not match the setup engine in the loader table")
    destination.write_bytes(image)


if __name__ == "__main__":
    extract_engine(Path(sys.argv[1]), Path(sys.argv[2]))

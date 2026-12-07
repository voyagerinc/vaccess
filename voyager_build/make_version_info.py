"""Writes version_info.txt for PyInstaller (--version-file) from APP_VERSION in voyager_license.py.

The license server reads this version from the uploaded EXE and refuses an upload whose typed version
differs, so a build can never be published under the wrong number.
"""
import os
import re

here = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(here, 'voyager_license.py'), encoding='utf-8').read()
version = re.search(r"^APP_VERSION\s*=\s*'([0-9]+(?:\.[0-9]+){1,3})'", src, re.M).group(1)
parts = [int(p) for p in version.split('.')] + [0, 0, 0]
four = tuple(parts[:4])

text = f"""VSVersionInfo(
  ffi=FixedFileInfo(filevers={four}, prodvers={four}, mask=0x3f, flags=0x0, OS=0x40004, fileType=0x1, subtype=0x0, date=(0, 0)),
  kids=[
    StringFileInfo([StringTable('040904B0', [
      StringStruct('CompanyName', 'Voyager'),
      StringStruct('FileDescription', 'Voyager RemoteApp Server Manager'),
      StringStruct('FileVersion', '{version}'),
      StringStruct('InternalName', 'Voyager_RemoteApp_Server_Manager'),
      StringStruct('OriginalFilename', 'Voyager_RemoteApp_Server_Manager.exe'),
      StringStruct('ProductName', 'Voyager RemoteApp Server Manager'),
      StringStruct('ProductVersion', '{version}')])]),
    VarFileInfo([VarStruct('Translation', [1033, 1200])])
  ]
)
"""
with open(os.path.join(here, 'version_info.txt'), 'w', encoding='utf-8') as f:
    f.write(text)
print(f'Server Manager version {version}')

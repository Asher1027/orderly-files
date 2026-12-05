"""Shared installed/portable data location without importing either UI toolkit."""
import os
import sys
from pathlib import Path


def default_data_dir():
    if getattr(sys,'frozen',False):
        folder=Path(sys.executable).resolve().parent
        if (folder/'便携模式.flag').is_file():
            return folder/'用户数据'
    return Path(os.environ.get('LOCALAPPDATA',str(Path.home())))/'GuiyiOrganizer'

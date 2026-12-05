"""Qt worker and models; all widget updates remain on the UI thread."""
from datetime import datetime

from PySide6.QtCore import Qt, QObject, Signal, QRunnable, QAbstractTableModel, QModelIndex
from PySide6.QtWidgets import QWidget, QVBoxLayout, QPushButton, QTableView, QHeaderView, QAbstractItemView


def size_text(size):
    for unit in ('B','KB','MB','GB','TB'):
        if size<1024 or unit=='TB':
            return f'{size:.1f} {unit}'
        size /= 1024


class JobSignals(QObject):
    finished = Signal(object, str)
    progress = Signal(str, int, int, str)


class Job(QRunnable):
    def __init__(self, function):
        super().__init__()
        self.function = function
        self.signals = JobSignals()

    def run(self):
        try:
            result = self.function()
        except Exception as exc:
            self.signals.finished.emit(None,str(exc))
        else:
            self.signals.finished.emit(result,'')


class DropArea(QWidget):
    paths_dropped = Signal(list)

    def __init__(self):
        super().__init__()
        self.setAcceptDrops(True)

    def dragEnterEvent(self, event):
        if event.mimeData().hasUrls() and all(u.isLocalFile() for u in event.mimeData().urls()):
            event.acceptProposedAction()

    def dropEvent(self, event):
        paths = [u.toLocalFile() for u in event.mimeData().urls() if u.isLocalFile()]
        if paths:
            self.paths_dropped.emit(paths)
            event.acceptProposedAction()


class TableModel(QAbstractTableModel):
    def __init__(self, columns, rows=None, checkable=False):
        super().__init__()
        self.columns = columns
        self.rows = rows or []
        self.checkable = checkable
        self.excluded = set()

    def rowCount(self, parent=QModelIndex()):
        return 0 if parent.isValid() else len(self.rows)

    def columnCount(self, parent=QModelIndex()):
        return 0 if parent.isValid() else len(self.columns)

    def headerData(self, section, orientation, role=Qt.DisplayRole):
        if role==Qt.DisplayRole and orientation==Qt.Horizontal:
            return self.columns[section][1]

    def data(self, index, role=Qt.DisplayRole):
        if not index.isValid():
            return None
        row = self.rows[index.row()]
        key = self.columns[index.column()][0]
        if role==Qt.UserRole:
            return row
        if role==Qt.CheckStateRole and self.checkable and index.column()==0:
            return Qt.Unchecked if index.row() in self.excluded else Qt.Checked
        if role==Qt.ToolTipRole:
            return str(row.get(key,''))
        if role!=Qt.DisplayRole:
            return None
        value = row.get(key,'')
        if key=='size':
            return size_text(value)
        if key=='mtime':
            return datetime.fromtimestamp(value/1e9).strftime('%Y-%m-%d %H:%M')
        if key=='tags':
            return ' · '.join(value)
        if key=='name' and row.get('favorite'):
            value='★ '+value
        if key=='name' and row.get('present')==0:
            value='（失效）'+value
        if key=='extension':
            return value.upper() or '无扩展名'
        return str(value)

    def flags(self, index):
        flags = super().flags(index)
        if self.checkable and index.column()==0:
            flags |= Qt.ItemIsUserCheckable
        return flags

    def setData(self,index,value,role=Qt.EditRole):
        if role==Qt.CheckStateRole and self.checkable and index.column()==0:
            if value==Qt.Unchecked.value or value==Qt.Unchecked:
                self.excluded.add(index.row())
            else:
                self.excluded.discard(index.row())
            self.dataChanged.emit(index,index,[role])
            return True
        return False

    def replace(self, rows):
        self.beginResetModel()
        self.rows = rows
        self.excluded.clear()
        self.endResetModel()


def table_view(model):
    table = QTableView()
    model.setParent(table)
    table.setModel(model)
    table.setSelectionBehavior(QAbstractItemView.SelectRows)
    table.setSelectionMode(QAbstractItemView.ExtendedSelection)
    table.setEditTriggers(QAbstractItemView.NoEditTriggers)
    table.verticalHeader().hide()
    table.verticalHeader().setDefaultSectionSize(36)
    table.setAlternatingRowColors(True)
    table.horizontalHeader().setSectionResizeMode(QHeaderView.Interactive)
    table.horizontalHeader().setStretchLastSection(True)
    table.setShowGrid(False)
    table.setWordWrap(False)
    return table


def button(text, callback, primary=False):
    result=QPushButton(text)
    result.setProperty('primary',primary)
    result.clicked.connect(callback)
    return result


def panel():
    widget=QWidget()
    widget.setObjectName('panel')
    layout=QVBoxLayout(widget)
    layout.setContentsMargins(16,16,16,16)
    layout.setSpacing(10)
    return widget,layout

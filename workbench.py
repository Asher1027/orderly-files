"""Qt workspace for browsing, finding and using files in managed libraries."""
import copy
import os
import threading
import time
import uuid
from datetime import datetime
from pathlib import Path

from PySide6.QtCore import Qt, QTimer, QThreadPool, QUrl
from PySide6.QtGui import QIcon, QPixmap, QDesktopServices, QKeySequence, QShortcut, QTextOption
from PySide6.QtWidgets import (QApplication,QMainWindow,QWidget,QVBoxLayout,QHBoxLayout,QLabel,
    QLineEdit,QComboBox,QSplitter,QTreeWidget,QTreeWidgetItem,QStackedWidget,QPlainTextEdit,
    QListWidget,QListWidgetItem,QCheckBox,QProgressBar,QDialog,QDialogButtonBox,QMessageBox,
    QFileDialog,QMenu,QInputDialog,QTabWidget,QTableWidget,QTableWidgetItem,QHeaderView,QSystemTrayIcon)

from catalog import Catalog, same_identity
from core import Organizer, plan, regular
from file_preview import preview_file
from managed import Registry, preset, STANDARDS, TEMPLATES, import_plan
from qt_helpers import Job, TableModel, DropArea, table_view, button, panel, size_text
from runtime_paths import default_data_dir
from session_state import SessionState
from task_control import TaskControl, ProcessLock
from version import APP_VERSION
from watcher import WatchStore, WatchScanner, path_key

TASK_LABELS={'interrupted':'待检查','needs_attention':'需核对','cancelled':'已取消','partial':'部分完成','failed':'失败','undone':'已撤销','completed':'已完成'}
ITEM_LABELS={'moved':'已迁移','failed':'失败','undone':'已撤销','pending':'待确认','cancelled':'已取消','queued':'待处理','restoring':'恢复中','needs_attention':'需核对'}
STYLE='''
QWidget { font-family:"Microsoft YaHei UI"; font-size:13px; color:#27304a; }
QMainWindow, #root { background:#f4f5fb; }
#header { background:#e9eafa; border-radius:16px; }
#panel { background:white; border:1px solid #e4e7f0; border-radius:12px; }
QLabel#title { font-size:23px; font-weight:700; color:#27304a; }
QLabel#section { font-size:16px; font-weight:600; }
QLabel#muted { color:#68758a; }
QPushButton { border:1px solid #dce0ed; border-radius:8px; padding:8px 14px; background:#fff; }
QPushButton:hover { background:#eef0ff; border-color:#a7afe4; }
QPushButton[primary="true"] { background:#5969cc; color:white; border-color:#5969cc; }
QPushButton:disabled { color:#a1a7b7; background:#f2f3f8; }
QLineEdit, QComboBox { background:white; border:1px solid #dce0ed; border-radius:7px; padding:7px; }
QTreeWidget, QListWidget, QTableView, QPlainTextEdit { background:white; border:0; alternate-background-color:#f8f9fd; }
QTreeWidget::item, QListWidget::item { padding:9px 4px; }
QTreeWidget::item:selected, QListWidget::item:selected { background:#e9ecff; color:#334bb0; }
QHeaderView::section { background:#f3f5fa; border:0; padding:9px; color:#69768d; }
QTableView::item:selected { background:#e9ecff; color:#27304a; }
QProgressBar { border:0; background:#e1e5f4; border-radius:4px; text-align:center; max-height:14px; }
QProgressBar::chunk { background:#7b88dd; border-radius:4px; }
QSplitter::handle { background:transparent; width:8px; }
'''


class Workbench(QMainWindow):
    def __init__(self, data_dir=None):
        super().__init__()
        self.data_dir=Path(data_dir) if data_dir else default_data_dir()
        self.instance_lock=ProcessLock(self.data_dir/'app.lock').acquire()
        try:
            self.registry=Registry(self.data_dir/'managed.json')
            self.catalog=Catalog(self.data_dir/'catalog.sqlite3')
            self.catalog.sync_libraries(self.registry.profiles)
            self.engine=Organizer(self.data_dir/'history')
            self.watch_store=WatchStore(self.data_dir/'watchers.json')
            self.watches=self.watch_store.load_watches()
            self.watch_scanner=WatchScanner()
            self.pending_store=SessionState(self.data_dir/'pending.json')
            self.session=self.pending_store.load()
        except Exception:
            self.instance_lock.release()
            raise
        self.pending_paths=self.session.get('paths',[])
        self.pool=QThreadPool(self)
        self.pool.setMaxThreadCount(4)
        self.jobs={}
        self.stop=threading.Event()
        self.closing=False
        self.indexing=False
        self.rescan_requested=False
        self.watch_scanning=False
        self.suggestions={}
        self.query_generation=0
        self.preview_generation=0
        self.mode='all'
        self.library_id=None
        self.tag=''
        self.offset=0
        self.sort_key='name'
        self.descending=False
        self.active_control=None
        self.active_watch_id=None
        self.last_record=None
        self.configuring=False
        self.setWindowTitle('归序 · 资料工作台')
        self.resize(1320,850)
        self.setMinimumSize(1040,680)
        self.logo_path=Path(__file__).parent/'assets'/'guixu-icon.png'
        self.setWindowIcon(QIcon(str(self.logo_path)))
        self.setStyleSheet(STYLE)
        self.build()
        self.setup_tray()
        self.reload_navigation()
        self.refresh_pending()
        self.query_timer=QTimer(self)
        self.query_timer.setSingleShot(True)
        self.query_timer.timeout.connect(self.search_now)
        self.preview_timer=QTimer(self)
        self.preview_timer.setSingleShot(True)
        self.preview_timer.timeout.connect(self.load_preview)
        self.watch_timer=QTimer(self)
        self.watch_timer.timeout.connect(self.watch_tick)
        self.watch_timer.start(5000)
        QShortcut(QKeySequence('Ctrl+F'),self,activated=self.search.setFocus)
        QShortcut(QKeySequence('Ctrl+R'),self,activated=self.refresh_index)
        QShortcut(QKeySequence('Ctrl+Z'),self,activated=lambda:self.undo_record(self.last_record) if self.last_record else None)
        QTimer.singleShot(0,self.startup)

    def job(self, function, callback, error=None):
        token=uuid.uuid4().hex
        job=Job(function)
        self.jobs[token]=job
        def completed(result, failure):
            self.jobs.pop(token,None)
            if self.closing:
                return
            if failure:
                if error:
                    error(failure)
                else:
                    self.notify(failure)
            else:
                callback(result)
        job.signals.finished.connect(completed,Qt.QueuedConnection)
        self.pool.start(job)
        return job

    def notify(self, text):
        self.statusBar().showMessage(text)
        QMessageBox.warning(self,'操作未完成',text)

    def build(self):
        root=QWidget()
        root.setObjectName('root')
        layout=QVBoxLayout(root)
        layout.setContentsMargins(20,16,20,16)
        layout.setSpacing(14)
        self.setCentralWidget(root)
        header=QWidget()
        header.setObjectName('header')
        top=QHBoxLayout(header)
        top.setContentsMargins(20,14,20,14)
        logo=QLabel()
        logo.setPixmap(QPixmap(str(self.logo_path)).scaled(40,40,Qt.KeepAspectRatio,Qt.SmoothTransformation))
        top.addWidget(logo)
        brand=QLabel('归序')
        brand.setObjectName('title')
        top.addWidget(brand)
        subtitle=QLabel('资料工作台  ·  v'+APP_VERSION)
        subtitle.setObjectName('muted')
        top.addWidget(subtitle)
        top.addStretch()
        top.addWidget(button('关于',self.show_about))
        top.addWidget(button('原位整理',self.local_organize))
        top.addWidget(button('自动分类 / 监视',self.show_watchers))
        top.addWidget(button('操作记录',self.show_history))
        top.addWidget(button('新增托管文件夹',self.add_library,True))
        layout.addWidget(header)
        self.taskbar=QWidget()
        task=QHBoxLayout(self.taskbar)
        task.setContentsMargins(8,0,8,0)
        self.task_label=QLabel()
        self.task_label.setWordWrap(True)
        task.addWidget(self.task_label,2)
        self.progress=QProgressBar()
        task.addWidget(self.progress,1)
        self.pause_btn=button('暂停',self.pause_task)
        self.cancel_btn=button('取消任务',self.cancel_task)
        task.addWidget(self.pause_btn)
        task.addWidget(self.cancel_btn)
        self.taskbar.hide()
        layout.addWidget(self.taskbar)
        splitter=QSplitter()
        left,left_layout=panel()
        left.setMinimumWidth(170)
        left.setMaximumWidth(280)
        left_layout.addWidget(QLabel('我的资料'))
        self.navigation=QTreeWidget()
        self.navigation.setHeaderHidden(True)
        self.navigation.itemSelectionChanged.connect(self.select_navigation)
        self.navigation.setContextMenuPolicy(Qt.CustomContextMenu)
        self.navigation.customContextMenuRequested.connect(self.library_menu)
        left_layout.addWidget(self.navigation)
        left_layout.addWidget(button('刷新资料库',self.refresh_index))
        self.tray_button=button('后台运行',self.hide_to_tray)
        left_layout.addWidget(self.tray_button)
        splitter.addWidget(left)
        middle=DropArea()
        middle.paths_dropped.connect(self.accept_paths)
        middle_layout=QVBoxLayout(middle)
        middle_layout.setContentsMargins(0,0,0,0)
        self.view_title=QLabel('全部资料')
        self.view_title.setObjectName('section')
        middle_layout.addWidget(self.view_title)
        self.stack=QStackedWidget()
        self.stack.addWidget(self.build_browser())
        self.stack.addWidget(self.build_collection())
        middle_layout.addWidget(self.stack)
        splitter.addWidget(middle)
        splitter.addWidget(self.build_details())
        splitter.setStretchFactor(1,1)
        splitter.setSizes([195,775,320])
        layout.addWidget(splitter,1)
        self.statusBar().showMessage('文件保留在原有位置；可拖入收集箱预览整理。')

    def build_browser(self):
        widget,layout=panel()
        row=QHBoxLayout()
        self.search=QLineEdit()
        self.search.setPlaceholderText('搜索文件名称  ·  Ctrl+F')
        self.search.textChanged.connect(self.schedule_search)
        row.addWidget(self.search,1)
        row.addWidget(button('加入收集箱',self.collect_selected))
        layout.addLayout(row)
        filters=QHBoxLayout()
        self.extension=QLineEdit()
        self.extension.setPlaceholderText('类型：pdf,png')
        self.extension.setMaximumWidth(155)
        self.extension.textChanged.connect(self.schedule_search)
        filters.addWidget(self.extension)
        self.time_filter=QComboBox()
        self.time_filter.addItems(['所有时间','最近 7 天','最近 30 天','今年'])
        self.time_filter.currentIndexChanged.connect(self.schedule_search)
        filters.addWidget(self.time_filter)
        self.size_filter=QComboBox()
        self.size_filter.addItems(['所有大小','小于 1 MB','1—100 MB','大于 100 MB'])
        self.size_filter.currentIndexChanged.connect(self.schedule_search)
        filters.addWidget(self.size_filter)
        self.show_missing=QCheckBox('显示失效记录')
        self.show_missing.stateChanged.connect(self.schedule_search)
        filters.addWidget(self.show_missing)
        filters.addStretch()
        layout.addLayout(filters)
        self.file_model=TableModel([('name','文件名称'),('extension','类型'),('size','大小'),('mtime','修改时间'),('tags','标签'),('path','真实位置')])
        self.file_table=table_view(self.file_model)
        self.file_table.setSortingEnabled(True)
        self.file_table.horizontalHeader().setSortIndicator(0,Qt.AscendingOrder)
        self.file_table.horizontalHeader().sortIndicatorChanged.connect(self.sort_changed)
        self.file_table.setColumnWidth(0,225)
        self.file_table.setColumnWidth(1,75)
        self.file_table.setColumnWidth(2,85)
        self.file_table.setColumnWidth(3,150)
        self.file_table.selectionModel().selectionChanged.connect(self.selection_changed)
        self.file_table.doubleClicked.connect(lambda _:self.open_selected())
        self.file_table.setContextMenuPolicy(Qt.CustomContextMenu)
        self.file_table.customContextMenuRequested.connect(self.file_menu)
        layout.addWidget(self.file_table,1)
        footer=QHBoxLayout()
        self.query_summary=QLabel('正在读取资料索引…')
        self.query_summary.setObjectName('muted')
        footer.addWidget(self.query_summary,1)
        self.prev_btn=button('上一页',lambda:self.change_page(-1))
        self.next_btn=button('下一页',lambda:self.change_page(1))
        footer.addWidget(self.prev_btn)
        footer.addWidget(self.next_btn)
        layout.addLayout(footer)
        return widget

    def build_collection(self):
        widget,layout=panel()
        hint=QLabel('拖入文件或文件夹，确认整理前会保留原位置。')
        hint.setWordWrap(True)
        layout.addWidget(hint)
        row=QHBoxLayout()
        row.addWidget(button('导入文件',lambda:self.accept_paths(QFileDialog.getOpenFileNames(self,'选择文件')[0])))
        row.addWidget(button('导入文件夹',lambda:self.accept_paths([p] if (p:=QFileDialog.getExistingDirectory(self,'选择来源文件夹')) else [])))
        row.addWidget(button('移出选中',self.remove_pending))
        row.addWidget(button('清空',self.clear_pending))
        row.addStretch()
        layout.addLayout(row)
        self.pending_list=QListWidget()
        self.pending_list.setSelectionMode(self.file_table.selectionMode())
        layout.addWidget(self.pending_list,1)
        choices=QHBoxLayout()
        choices.addWidget(QLabel('归档目标'))
        self.target=QComboBox()
        self.target.currentIndexChanged.connect(self.save_session)
        choices.addWidget(self.target,1)
        choices.addWidget(button('编辑规则',self.edit_rules))
        layout.addLayout(choices)
        options=QHBoxLayout()
        self.recursive=QCheckBox('包含子文件夹')
        self.recursive.setChecked(bool(self.session.get('recursive',False)))
        self.recursive.stateChanged.connect(self.save_session)
        options.addWidget(self.recursive)
        self.preserve_tree=QCheckBox('保留来源内部层级')
        self.preserve_tree.setToolTip('递归导入文件夹时，在分类目录内保留来源的子文件夹。')
        self.preserve_tree.setChecked(bool(self.session.get('preserve_tree',False)))
        self.preserve_tree.toggled.connect(lambda checked:self.recursive.setChecked(True) if checked else None)
        self.recursive.toggled.connect(lambda checked:self.preserve_tree.setChecked(False) if not checked else None)
        self.preserve_tree.toggled.connect(self.save_session)
        options.addWidget(self.preserve_tree)
        self.import_extensions=QLineEdit(self.session.get('extensions',''))
        self.import_extensions.setPlaceholderText('扩展名筛选，可留空')
        options.addWidget(self.import_extensions,1)
        options.addWidget(button('预览整理',self.preview_import,True))
        layout.addLayout(options)
        return widget

    def build_details(self):
        widget,layout=panel()
        widget.setMinimumWidth(265)
        widget.setMaximumWidth(450)
        self.detail_title=QLabel('选中文件查看详情')
        self.detail_title.setObjectName('section')
        self.detail_title.setWordWrap(True)
        layout.addWidget(self.detail_title)
        self.detail_properties=QPlainTextEdit('预览、真实位置、标签和收藏会显示在这里。')
        self.detail_properties.setReadOnly(True)
        self.detail_properties.setWordWrapMode(QTextOption.WrapAnywhere)
        self.detail_properties.setMaximumHeight(125)
        layout.addWidget(self.detail_properties)
        self.preview_stack=QStackedWidget()
        self.image_preview=QLabel('暂无预览')
        self.image_preview.setAlignment(Qt.AlignCenter)
        self.image_preview.setWordWrap(True)
        self.image_preview.setMinimumHeight(120)
        self.image_preview.setTextFormat(Qt.PlainText)
        self.text_preview=QPlainTextEdit()
        self.text_preview.setReadOnly(True)
        self.preview_stack.addWidget(self.image_preview)
        self.preview_stack.addWidget(self.text_preview)
        layout.addWidget(self.preview_stack,1)
        self.preview_note=QLabel()
        self.preview_note.setWordWrap(True)
        self.preview_note.setObjectName('muted')
        layout.addWidget(self.preview_note)
        self.tags_edit=QLineEdit()
        self.tags_edit.setPlaceholderText('标签，用逗号分隔')
        layout.addWidget(self.tags_edit)
        self.tags_btn=button('保存标签',self.save_tags)
        self.favorite_btn=button('加入收藏',self.toggle_favorite)
        label_actions=QHBoxLayout()
        label_actions.addWidget(self.tags_btn)
        label_actions.addWidget(self.favorite_btn)
        layout.addLayout(label_actions)
        layout.addWidget(button('用默认程序打开',self.open_selected,True))
        bottom=QHBoxLayout()
        bottom.addWidget(button('定位文件',self.locate_selected))
        bottom.addWidget(button('复制路径',self.copy_paths))
        layout.addLayout(bottom)
        self.tags_btn.setEnabled(False)
        self.favorite_btn.setEnabled(False)
        return widget

    def startup(self):
        if self.closing:
            return
        warnings=[self.registry.warning,self.pending_store.warning,self.watch_store.warning,*self.engine.store.warnings]
        if any(warnings):
            QMessageBox.warning(self,'数据读取提示','\n'.join(w for w in warnings if w))
        self.search_now()
        def reconcile():
            records=self.engine.recover()
            for record in reversed(self.engine.history()):
                self.catalog.apply_record(record)
            return records
        self.configuring=True
        def ready(records):
            self.configuring=False
            if records:
                self.last_record=records[0]
            self.refresh_index()
        def failed(text):
            self.configuring=False
            self.notify('资料记录检查未完成：'+text)
        self.job(reconcile,ready,failed)

    def reload_navigation(self):
        current=(self.mode,self.library_id,self.tag)
        self.navigation.blockSignals(True)
        self.navigation.clear()
        selected=None
        for label,mode in [('全部资料','all'),('收藏文件','favorites'),('托管归档 / 收集箱','collection')]:
            item=QTreeWidgetItem([label])
            item.setData(0,Qt.UserRole,(mode,None,''))
            self.navigation.addTopLevelItem(item)
            if current==(mode,None,''):
                selected=item
        group=QTreeWidgetItem(['托管文件夹'])
        group.setFlags(group.flags() & ~Qt.ItemIsSelectable)
        self.navigation.addTopLevelItem(group)
        for library in self.catalog.libraries():
            label=('★ ' if library['favorite'] else '')+library['name']
            item=QTreeWidgetItem([label])
            item.setToolTip(0,library['path'])
            item.setData(0,Qt.UserRole,('library',library['id'],''))
            group.addChild(item)
            if current==('library',library['id'],''):
                selected=item
        group.setExpanded(True)
        tags=QTreeWidgetItem(['标签'])
        tags.setFlags(tags.flags() & ~Qt.ItemIsSelectable)
        self.navigation.addTopLevelItem(tags)
        for tag in self.catalog.tags():
            item=QTreeWidgetItem([tag])
            item.setData(0,Qt.UserRole,('tag',None,tag))
            tags.addChild(item)
            if current==('tag',None,tag):
                selected=item
        tags.setExpanded(True)
        if selected is None:
            selected=self.navigation.topLevelItem(0)
            self.mode,self.library_id,self.tag='all',None,''
        self.navigation.setCurrentItem(selected)
        self.navigation.blockSignals(False)
        remembered=self.target.currentData() or self.session.get('selected_id')
        self.target.blockSignals(True)
        self.target.clear()
        for profile in self.registry.profiles:
            self.target.addItem(profile['name'],profile['id'])
        index=self.target.findData(remembered)
        if index>=0:
            self.target.setCurrentIndex(index)
        self.target.blockSignals(False)

    def select_navigation(self):
        item=self.navigation.currentItem()
        data=item.data(0,Qt.UserRole) if item else None
        if not data:
            return
        self.mode,self.library_id,self.tag=data
        self.view_title.setText(item.text(0))
        self.stack.setCurrentIndex(1 if self.mode=='collection' else 0)
        if self.library_id:
            index=self.target.findData(self.library_id)
            if index>=0:
                self.target.setCurrentIndex(index)
        self.schedule_search()

    def schedule_search(self,*args):
        self.offset=0
        self.query_generation+=1
        if hasattr(self,'query_timer'):
            self.query_timer.start(160)

    def sort_changed(self,column,order):
        self.sort_key={0:'name',1:'type',2:'size',3:'modified'}.get(column,'name')
        self.descending=order==Qt.DescendingOrder
        self.schedule_search()

    def search_now(self):
        self.query_generation+=1
        generation=self.query_generation
        now=datetime.now()
        since={1:time.time_ns()-7*86400*10**9,2:time.time_ns()-30*86400*10**9,
               3:int(datetime(now.year,1,1).timestamp()*10**9)}.get(self.time_filter.currentIndex())
        size_range={1:(None,1024**2-1),2:(1024**2,100*1024**2),3:(100*1024**2+1,None)}.get(self.size_filter.currentIndex(),(None,None))
        options=dict(text=self.search.text(),library_id=self.library_id,extension=self.extension.text(),tag=self.tag,
                     favorites=self.mode=='favorites',include_missing=self.show_missing.isChecked(),since=since,
                     min_size=size_range[0],max_size=size_range[1],sort=self.sort_key,descending=self.descending,offset=self.offset)
        def ready(result):
            if generation!=self.query_generation:
                return
            if self.offset and self.offset>=result['total']:
                self.offset=((result['total']-1)//200)*200 if result['total'] else 0
                self.search_now()
                return
            selected={row['id'] for row in self.selected_rows()}
            self.file_table.selectionModel().blockSignals(True)
            self.file_model.replace(result['rows'])
            from PySide6.QtCore import QItemSelectionModel
            for index,row in enumerate(result['rows']):
                if row['id'] in selected:
                    self.file_table.selectionModel().select(self.file_model.index(index,0),QItemSelectionModel.Select|QItemSelectionModel.Rows)
            self.file_table.selectionModel().blockSignals(False)
            self.selection_changed()
            page=self.offset//200+1
            self.query_summary.setText(f'{result["total"]} 个文件 · 第 {page} 页 · '+('索引更新中' if self.indexing else '名称与属性搜索'))
            self.prev_btn.setEnabled(self.offset>0)
            self.next_btn.setEnabled(self.offset+len(result['rows'])<result['total'])
            libraries=self.catalog.libraries()
            relevant=[lib for lib in libraries if self.library_id is None or lib['id']==self.library_id]
            errors=[lib['name']+'：'+lib['error'] for lib in relevant if lib['error']]
            if errors:
                self.statusBar().showMessage('部分资料库暂不可用，保留上次记录。'+errors[0])
            elif relevant:
                timestamps=[lib['scanned'] for lib in relevant if lib['scanned']]
                if timestamps:
                    self.statusBar().showMessage('资料索引更新于 '+datetime.fromtimestamp(max(timestamps)).strftime('%m-%d %H:%M')+'；外部移动或修改后可刷新。')
            elif self.mode!='collection':
                self.statusBar().showMessage('先新增资料库；添加只建立管理记录，不会移动已有文件。')
        self.job(lambda:self.catalog.query(**options),ready,error=lambda text:self.query_summary.setText(text) if generation==self.query_generation else None)

    def change_page(self,direction):
        self.offset=max(0,self.offset+direction*200)
        self.search_now()

    def refresh_index(self):
        if self.indexing:
            self.rescan_requested=True
            return
        self.indexing=True
        self.statusBar().showMessage('正在后台读取资料库，仍可搜索和浏览已有记录。')
        def done(reports):
            self.indexing=False
            self.reload_navigation()
            self.search_now()
            if self.rescan_requested:
                self.rescan_requested=False
                self.refresh_index()
        def failed(text):
            self.indexing=False
            self.statusBar().showMessage('资料库刷新未完成：'+text)
        self.job(lambda:self.catalog.scan(stop=self.stop),done,failed)

    def selected_rows(self):
        return [self.file_model.rows[i.row()] for i in sorted(self.file_table.selectionModel().selectedRows(),key=lambda i:i.row())]

    def selection_changed(self,*args):
        self.preview_generation+=1
        rows=self.selected_rows()
        self.tags_btn.setEnabled(bool(rows))
        self.favorite_btn.setEnabled(bool(rows))
        self.image_preview.setPixmap(QPixmap())
        self.image_preview.setText('正在读取预览…' if rows else '选中文件即可预览')
        self.preview_stack.setCurrentIndex(0)
        self.text_preview.clear()
        self.preview_note.clear()
        if not rows:
            self.detail_title.setText('选中文件查看详情')
            self.detail_properties.setPlainText('文件名称、属性和真实位置会显示在这里。')
            self.tags_edit.clear()
            return
        row=rows[0]
        self.detail_title.setText(row['name'] if len(rows)==1 else f'已选 {len(rows)} 个文件')
        self.detail_properties.setPlainText(f'{size_text(row["size"])} · {datetime.fromtimestamp(row["mtime"]/1e9):%Y-%m-%d %H:%M}\n{row["path"]}')
        self.tags_edit.setText(', '.join(row['tags']) if len(rows)==1 else '')
        self.tags_edit.setPlaceholderText('为所选文件统一设置标签' if len(rows)>1 else '标签，用逗号分隔')
        self.favorite_btn.setText('取消收藏' if all(r['favorite'] for r in rows) else '加入收藏')
        if hasattr(self,'preview_timer'):
            self.preview_timer.start(100)

    def load_preview(self):
        rows=self.selected_rows()
        if not rows:
            return
        row=copy.deepcopy(rows[0])
        generation=self.preview_generation
        def read():
            path=Path(row['path'])
            if not row['present'] or not regular(path) or not same_identity(row,path.stat()):
                raise ValueError('文件位置或身份已变化，请刷新资料库。')
            try:
                return preview_file(path)
            except Exception as exc:
                return {'kind':'properties','note':'暂无法解析预览，可用默认程序打开。'+str(exc)}
        def done(result):
            if generation!=self.preview_generation:
                return
            self.preview_note.setText(result['note'])
            if result['kind']=='text':
                self.text_preview.setPlainText(result['text'])
                self.preview_stack.setCurrentIndex(1)
            elif result['kind']=='image':
                pixmap=QPixmap()
                pixmap.loadFromData(result['image'])
                self.image_preview.setPixmap(pixmap.scaled(max(120,self.image_preview.width()-12),max(120,self.image_preview.height()-12),Qt.KeepAspectRatio,Qt.SmoothTransformation))
                self.preview_stack.setCurrentIndex(0)
            else:
                self.image_preview.setText('可通过下方按钮打开此文件')
        def failed(text):
            if generation==self.preview_generation:
                self.image_preview.setText('文件暂不可预览')
                self.preview_note.setText(text)
                self.tags_btn.setEnabled(False)
                self.favorite_btn.setEnabled(False)
        self.job(read,done,failed)

    def save_tags(self):
        ids=[r['id'] for r in self.selected_rows()]
        if ids:
            text=self.tags_edit.text()
            self.job(lambda:self.catalog.set_labels(ids,tags=text),lambda _:self.labels_saved())

    def toggle_favorite(self):
        rows=self.selected_rows()
        if rows:
            ids=[r['id'] for r in rows]
            favorite=not all(r['favorite'] for r in rows)
            self.job(lambda:self.catalog.set_labels(ids,favorite=favorite),lambda _:self.labels_saved())

    def labels_saved(self):
        self.reload_navigation()
        self.search_now()

    def open_selected(self):
        rows=self.selected_rows()
        if not rows:
            return
        row=copy.deepcopy(rows[0])
        def verify():
            path=Path(row['path'])
            if not regular(path) or not same_identity(row,path.stat()):
                raise ValueError('文件位置或身份已变化，请刷新后重新选择。')
            return str(path)
        def open_path(path):
            if not QDesktopServices.openUrl(QUrl.fromLocalFile(path)):
                self.notify('没有可打开此文件的默认程序。')
        self.job(verify,open_path)

    def locate_selected(self):
        rows=self.selected_rows()
        if not rows:
            return
        path=Path(rows[0]['path'])
        def verify():
            if not path.parent.is_dir():
                raise ValueError('原文件夹不可用，请检查磁盘连接。')
            return path
        def locate(path):
            if os.name=='nt' and path.exists():
                import subprocess
                subprocess.Popen(['explorer.exe','/select,',str(path)])
            else:
                QDesktopServices.openUrl(QUrl.fromLocalFile(str(path.parent)))
        self.job(verify,locate)

    def copy_paths(self):
        QApplication.clipboard().setText('\n'.join(r['path'] for r in self.selected_rows()))

    def file_menu(self,position):
        if not self.selected_rows():
            return
        menu=QMenu(self)
        for title,callback in [('打开',self.open_selected),('定位文件',self.locate_selected),('复制路径',self.copy_paths),('切换收藏',self.toggle_favorite),('加入收集箱',self.collect_selected)]:
            menu.addAction(title,callback)
        menu.exec(self.file_table.viewport().mapToGlobal(position))

    def library_menu(self,position):
        item=self.navigation.itemAt(position)
        data=item.data(0,Qt.UserRole) if item else None
        if not data or data[0]!='library':
            return
        library=next(lib for lib in self.catalog.libraries() if lib['id']==data[1])
        menu=QMenu(self)
        menu.addAction('取消资料库收藏' if library['favorite'] else '收藏资料库',lambda:(self.catalog.favorite_library(library['id'],not library['favorite']),self.reload_navigation()))
        menu.addAction('编辑分类规则',lambda:self.edit_rules(library['id']))
        menu.addAction('移除资料库记录',lambda:self.remove_library(library['id']))
        menu.exec(self.navigation.viewport().mapToGlobal(position))

    def accept_paths(self,paths):
        seen={path_key(p) for p in self.pending_paths}
        for raw in paths:
            if raw and path_key(raw) not in seen:
                self.pending_paths.append(os.path.abspath(raw))
                seen.add(path_key(raw))
        self.refresh_pending()
        self.save_session()
        self.navigation.setCurrentItem(self.navigation.topLevelItem(2))

    def collect_selected(self):
        self.accept_paths([r['path'] for r in self.selected_rows()])

    def refresh_pending(self):
        selected={i.data(Qt.UserRole) for i in self.pending_list.selectedItems()}
        self.pending_list.clear()
        for path in self.pending_paths:
            item=QListWidgetItem(Path(path).name+'\n'+path)
            item.setData(Qt.UserRole,path)
            item.setToolTip(path)
            self.pending_list.addItem(item)
            item.setSelected(path in selected)

    def remove_pending(self):
        selected={i.data(Qt.UserRole) for i in self.pending_list.selectedItems()}
        self.pending_paths=[p for p in self.pending_paths if p not in selected]
        self.refresh_pending()
        self.save_session()

    def clear_pending(self):
        self.pending_paths=[]
        self.refresh_pending()
        self.save_session()

    def save_session(self,*args):
        if not hasattr(self,'recursive'):
            return
        self.session={'paths':self.pending_paths,'selected_id':self.target.currentData(),'recursive':self.recursive.isChecked(),'extensions':self.import_extensions.text(),'preserve_tree':self.preserve_tree.isChecked() if hasattr(self,'preserve_tree') else False}
        try:
            self.pending_store.save(self.session)
        except OSError as exc:
            self.statusBar().showMessage('收集箱保存失败：'+str(exc))

    def configuration_allowed(self):
        if self.active_control or self.configuring:
            QMessageBox.information(self,'正在处理','请先完成当前任务，再修改资料库或监视设置。浏览和搜索可以继续使用。')
            return False
        return True

    def configuration_job(self,function,callback):
        self.configuring=True
        def done(result):
            self.configuring=False
            self.reload_navigation()
            self.save_session()
            callback(result)
        def failed(text):
            self.configuring=False
            self.notify(text)
        self.job(function,done,failed)

    def add_library(self,path=None):
        if not self.configuration_allowed():
            return
        path=path or QFileDialog.getExistingDirectory(self,'选择已有资料库文件夹')
        if not path:
            return
        def add():
            raw=Path(path).absolute()
            if raw.is_symlink() or getattr(raw,'is_junction',lambda:False)():
                raise ValueError('请选择普通文件夹，不要选择目录链接。')
            root=raw.resolve(strict=True)
            if not root.is_dir():
                raise ValueError('资料库不是文件夹。')
            for profile in self.registry.profiles:
                if path_key(profile['path'])==path_key(root):
                    return profile['id']
            profile={'id':uuid.uuid4().hex,'name':root.name or str(root),'path':str(root),'standard':'文件类型',
                     'rules':preset('文件类型'),'fallback':'其他文件'}
            self.registry.write(self.registry.profiles+[profile])
            self.catalog.sync_libraries(self.registry.profiles)
            return profile['id']
        def done(profile_id):
            self.select_library(profile_id)
            self.refresh_index()
        self.configuration_job(add,done)

    def select_library(self,profile_id):
        group=self.navigation.topLevelItem(3)
        for i in range(group.childCount()):
            item=group.child(i)
            if item.data(0,Qt.UserRole)[1]==profile_id:
                self.navigation.setCurrentItem(item)
                break

    def remove_library(self,profile_id):
        if not self.configuration_allowed():
            return
        if QMessageBox.question(self,'移除资料库','移除这份管理记录和关联监视？文件会保留在原位置。')!=QMessageBox.Yes:
            return
        def remove():
            self.registry.remove(profile_id)
            watches=[w for w in self.watches if w['profile_id']!=profile_id]
            self.watch_store.save_watches(watches)
            self.watches=watches
            self.catalog.sync_libraries(self.registry.profiles)
        self.configuration_job(remove,lambda _:self.search_now())

    def edit_rules(self,profile_id=None):
        if not self.configuration_allowed():
            return
        profile_id=profile_id or self.target.currentData()
        profile=next((p for p in self.registry.profiles if p['id']==profile_id),None)
        if not profile:
            QMessageBox.information(self,'选择资料库','请先新增或选择资料库。')
            return
        dialog=QDialog(self)
        dialog.setWindowTitle('分类规则 · '+profile['name'])
        dialog.resize(650,560)
        layout=QVBoxLayout(dialog)
        hint=QLabel('规则按顺序匹配。保存时会创建分类目录，已有文件不会移动。')
        hint.setWordWrap(True)
        layout.addWidget(hint)
        name=QLineEdit(profile['name'])
        layout.addWidget(name)
        location=QLabel(profile['path'])
        location.setWordWrap(True)
        layout.addWidget(location)
        row=QHBoxLayout()
        standard=QComboBox()
        standard.addItems(STANDARDS)
        standard.setCurrentText(profile['standard'])
        row.addWidget(standard)
        rules=QTableWidget(0,2)
        rules.setHorizontalHeaderLabels(['分类文件夹','匹配内容'])
        rules.horizontalHeader().setSectionResizeMode(QHeaderView.Stretch)
        def fill(values):
            rules.setRowCount(len(values))
            for i,rule in enumerate(values):
                rules.setItem(i,0,QTableWidgetItem(rule['name']))
                rules.setItem(i,1,QTableWidgetItem(rule['match']))
        fill(profile['rules'])
        row.addWidget(button('使用预设',lambda:fill(preset(standard.currentText()))))
        layout.addLayout(row)
        help_text=QLabel('组合条件示例：关键词=合同,协议;扩展名=pdf,docx;月份=2026-11。条件之间同时满足，逗号表示任一匹配。')
        help_text.setWordWrap(True)
        layout.addWidget(help_text)
        template_row=QHBoxLayout()
        template_row.addWidget(QLabel('场景模板'))
        template=QComboBox()
        template.addItems(list(TEMPLATES))
        template_row.addWidget(template)
        def apply_template():
            standard.setCurrentText('组合条件')
            fill(TEMPLATES[template.currentText()])
        template_row.addWidget(button('应用模板',apply_template))
        layout.addLayout(template_row)
        layout.addWidget(rules,1)
        controls=QHBoxLayout()
        def add():
            i=rules.rowCount()
            rules.insertRow(i)
            rules.setItem(i,0,QTableWidgetItem(f'分类{i+1}'))
            rules.setItem(i,1,QTableWidgetItem(''))
        def shift(delta):
            i=rules.currentRow()
            target=i+delta
            if i>=0 and 0<=target<rules.rowCount():
                for col in (0,1):
                    current=rules.takeItem(i,col)
                    other=rules.takeItem(target,col)
                    rules.setItem(i,col,other)
                    rules.setItem(target,col,current)
                rules.selectRow(target)
        controls.addWidget(button('新增规则',add))
        controls.addWidget(button('删除选中',lambda:rules.removeRow(rules.currentRow()) if rules.currentRow()>=0 else None))
        controls.addWidget(button('上移',lambda:shift(-1)))
        controls.addWidget(button('下移',lambda:shift(1)))
        layout.addLayout(controls)
        fallback=QLineEdit(profile['fallback'])
        fallback.setPlaceholderText('未匹配文件的分类文件夹')
        layout.addWidget(fallback)
        buttons=QDialogButtonBox(QDialogButtonBox.Save|QDialogButtonBox.Cancel)
        buttons.rejected.connect(dialog.reject)
        def save():
            updated=dict(profile,name=name.text().strip(),standard=standard.currentText(),fallback=fallback.text().strip(),
                         rules=[{'name':rules.item(i,0).text().strip() if rules.item(i,0) else '',
                                 'match':rules.item(i,1).text().strip() if rules.item(i,1) else ''} for i in range(rules.rowCount())])
            from managed import check_profile
            try:
                if not updated['name']:
                    raise ValueError('资料库名称不能为空。')
                check_profile(updated)
            except ValueError as exc:
                self.notify(str(exc))
                return
            dialog.accept()
            def write():
                result=self.registry.save(updated)
                self.catalog.sync_libraries(self.registry.profiles)
                return result
            self.configuration_job(write,lambda _:self.refresh_index())
        buttons.accepted.connect(save)
        layout.addWidget(buttons)
        dialog.exec()

    def preview_import(self):
        profile=next((copy.deepcopy(p) for p in self.registry.profiles if p['id']==self.target.currentData()),None)
        selected=[i.data(Qt.UserRole) for i in self.pending_list.selectedItems()]
        paths=selected or list(self.pending_paths)
        if not profile or not paths:
            QMessageBox.information(self,'准备整理','请加入来源文件，并选择归档目标。')
            return
        recursive,extensions=self.recursive.isChecked(),self.import_extensions.text()
        preserve_tree=self.preserve_tree.isChecked()
        self.save_session()
        self.statusBar().showMessage('正在后台生成整理预览…')
        self.job(lambda:import_plan(profile,paths,recursive,extensions,preserve_tree),self.show_plan)

    def local_organize(self):
        folder=QFileDialog.getExistingDirectory(self,'选择原位整理文件夹')
        if not folder:
            return
        mode,ok=QInputDialog.getItem(self,'原位整理','分类方式',['文件类型','修改月份','类型 / 月份'],0,False)
        if ok:
            value={'文件类型':'type','修改月份':'date','类型 / 月份':'type_date'}[mode]
            self.job(lambda:plan(folder,value),self.show_plan)

    def show_plan(self,preview):
        dialog=QDialog(self)
        dialog.setWindowTitle('整理预览')
        dialog.resize(1040,650)
        layout=QVBoxLayout(dialog)
        summary=QLabel(f'{len(preview["rows"])} 个文件 · {size_text(sum(r["size"] for r in preview["rows"]))} · 跳过 {preview["skipped"]} 项\n目标：{preview["root"]}')
        summary.setWordWrap(True)
        layout.addWidget(summary)
        tabs=QTabWidget()
        model=TableModel([('source','原文件'),('target','目的地'),('reason','匹配原因'),('conflict','重名处理'),('size','大小')],preview['rows'],checkable=True)
        table=table_view(model)
        table.setColumnWidth(0,420)
        table.setColumnWidth(1,420)
        tabs.addTab(table,'待整理文件（取消勾选可排除）')
        skipped=table_view(TableModel([('source','跳过的项目'),('reason','原因')],preview.get('skipped_items',[])))
        tabs.addTab(skipped,'跳过原因')
        layout.addWidget(tabs,1)
        footer=QHBoxLayout()
        def exclude():
            model.excluded.update(i.row() for i in table.selectionModel().selectedRows())
            if model.rows:
                model.dataChanged.emit(model.index(0,0),model.index(len(model.rows)-1,0),[Qt.CheckStateRole])
        footer.addWidget(button('排除选中',exclude))
        def change_destination():
            selection=table.selectionModel().selectedRows()
            if len(selection)!=1:
                QMessageBox.information(dialog,'选择文件','请选择一个文件，再调整目的地。')
                return
            index=selection[0].row()
            directory=QFileDialog.getExistingDirectory(dialog,'选择目标资料库内的文件夹',preview['root'])
            if not directory:
                return
            from core import validate
            row=preview['rows'][index]
            target=Path(directory)/Path(row['source']).name
            try:
                validate(Path(preview['root']),target)
                if target.exists() or target.is_symlink() or any(i!=index and path_key(r['target'])==path_key(target) for i,r in enumerate(preview['rows'])):
                    raise ValueError('目标文件已存在或被其他项目占用，请选择其他文件夹。')
                if path_key(target)==path_key(row['source']):
                    raise ValueError('目标与来源相同，请选择其他文件夹。')
            except (ValueError,OSError) as exc:
                QMessageBox.warning(dialog,'无法调整目的地',str(exc))
                return
            row.update(target=str(target),reason='用户指定目的地',conflict='无')
            model.dataChanged.emit(model.index(index,0),model.index(index,model.columnCount()-1))
        footer.addWidget(button('调整选中目的地',change_destination))
        footer.addStretch()
        footer.addWidget(button('取消',dialog.reject))
        def execute():
            if self.active_control or self.configuring:
                QMessageBox.information(self,'正在处理','当前文件任务完成后再确认这次整理。浏览和搜索可以继续。')
                return
            chosen=[r for i,r in enumerate(preview['rows']) if i not in model.excluded]
            if not chosen:
                return
            excluded=[{'source':r['source'],'reason':'用户在预览中排除'} for i,r in enumerate(preview['rows']) if i in model.excluded]
            actual=dict(preview,rows=chosen,skipped=preview['skipped']+len(excluded),skipped_items=preview.get('skipped_items',[])+excluded)
            dialog.accept()
            self.start_plan(actual)
        confirm=button('确认整理',execute,True)
        confirm.setEnabled(bool(preview['rows']))
        footer.addWidget(confirm)
        layout.addLayout(footer)
        self.plan_dialog=dialog
        self.plan_model=model
        self.plan_confirm=confirm
        dialog.show()

    def run_operation(self,title,function,callback,watch_id=None):
        if self.active_control or self.configuring:
            QMessageBox.information(self,'正在处理','请先完成当前文件任务。浏览和搜索可以继续使用。')
            return
        control=TaskControl()
        self.active_control=control
        self.active_watch_id=watch_id
        self.taskbar.show()
        self.task_label.setText(title+'…')
        self.progress.setRange(0,0)
        self.pause_btn.setText('暂停')
        self.pause_btn.setEnabled(True)
        self.cancel_btn.setEnabled(True)
        clock=[0]
        def progress(completed,total,name):
            now=time.monotonic()
            if now-clock[0]>=.1 or completed==total:
                clock[0]=now
                job.signals.progress.emit(title,completed,total,name)
        def phase(stage,completed,total,name):
            now=time.monotonic()
            if now-clock[0]>=.1:
                clock[0]=now
                job.signals.progress.emit(stage,int(100*completed/max(1,total)),100,f'{name} · {size_text(completed)} / {size_text(total)}')
        job=Job(lambda:function(control,progress,phase))
        token=uuid.uuid4().hex
        self.jobs[token]=job
        def update(stage,completed,total,name):
            if self.closing or self.active_control is not control or control.paused or control.cancelled:
                return
            self.task_label.setText(f'{stage} · {name}')
            self.progress.setRange(0,max(1,total))
            self.progress.setValue(completed)
        def done(result,error):
            self.jobs.pop(token,None)
            self.active_control=None
            self.active_watch_id=None
            self.taskbar.hide()
            if self.closing:
                return
            if error:
                self.statusBar().showMessage('操作未完成，请查看记录：'+error)
                if watch_id is None:
                    self.notify(error)
            else:
                callback(result)
            self.refresh_index()
        job.signals.progress.connect(update,Qt.QueuedConnection)
        job.signals.finished.connect(done,Qt.QueuedConnection)
        self.pool.start(job)

    def start_plan(self,preview,watch_id=None):
        def execute(control,progress,phase):
            self.catalog.annotate_plan(preview)
            record=self.engine.execute(preview,progress,control,phase)
            try:
                self.catalog.apply_record(record)
            except Exception as exc:
                record['index_warning']='文件结果已记录，但资料索引需刷新：'+str(exc)
            return record
        self.run_operation('整理文件',execute,self.plan_completed,watch_id)

    def plan_completed(self,record):
        self.last_record=record
        moved={path_key(i['source']) for i in record['items'] if i['status']=='moved'}
        self.pending_paths=[p for p in self.pending_paths if path_key(p) not in moved]
        self.refresh_pending()
        self.save_session()
        counts={state:sum(i['status']==state for i in record['items']) for state in ('moved','failed','cancelled','needs_attention')}
        self.statusBar().showMessage(f'成功 {counts["moved"]} · 失败 {counts["failed"]} · 取消 {counts["cancelled"]} · 需核对 {counts["needs_attention"]}；结果已保存，可到操作记录重试或撤销。'+record.get('index_warning',''))

    def pause_task(self):
        if self.active_control:
            if self.active_control.paused:
                self.active_control.resume()
                self.pause_btn.setText('暂停')
                self.task_label.setText('继续处理…')
            else:
                self.active_control.pause()
                self.pause_btn.setText('继续')
                self.task_label.setText('当前文件完成后暂停；浏览和搜索仍可使用。')

    def cancel_task(self):
        if self.active_control:
            if self.active_watch_id:
                updated=copy.deepcopy(self.watches)
                for watch in updated:
                    if watch['id']==self.active_watch_id:
                        watch['enabled']=False
                try:
                    self.watch_store.save_watches(updated)
                    self.watches=updated
                except OSError as exc:
                    self.statusBar().showMessage('监视暂停设置未保存：'+str(exc))
            self.active_control.cancel()
            self.pause_btn.setEnabled(False)
            self.cancel_btn.setEnabled(False)
            self.task_label.setText('当前文件完成后停止，其余文件保留。')

    def protect_restored(self,path):
        updated=copy.deepcopy(self.watches)
        changed=False
        for watch in updated:
            if path_key(path.parent)==path_key(watch['source']):
                excluded=watch.setdefault('excluded',[])
                if path_key(path) not in excluded:
                    excluded.append(path_key(path))
                    changed=True
        if changed:
            self.watch_store.save_watches(updated)
            self.watches=updated

    def undo_record(self,record,indices=None):
        if not record:
            return
        def undo(control,progress,phase):
            latest=next((r for r in self.engine.history() if r['id']==record['id']),record)
            count,errors=self.engine.undo(latest,indices,self.protect_restored,control,phase)
            try:
                self.catalog.apply_record(latest)
            except Exception as exc:
                errors.append('文件恢复结果已记录，但资料索引需刷新：'+str(exc))
            return latest,count,errors
        def done(result):
            self.last_record,count,errors=result
            self.statusBar().showMessage(f'已恢复 {count} 个文件，未恢复 {len(errors)} 个。监视来源中的恢复路径已排除自动整理。')
            if errors:
                QMessageBox.warning(self,'部分文件未恢复','\n'.join(errors[:12]))
        self.run_operation('恢复原位置',undo,done)

    def retry_record(self,record,indices=None):
        def preview():
            latest=next((r for r in self.engine.history() if r['id']==record['id']),record)
            return self.engine.retry_plan(latest,indices)
        self.job(preview,self.show_plan)

    def check_interrupted(self,callback=None):
        def reconcile(control,progress,phase):
            records=self.engine.recover()
            for record in records:
                self.catalog.apply_record(record)
            return records
        self.run_operation('检查未完成任务',reconcile,callback or (lambda records:self.statusBar().showMessage(f'已检查 {len(records)} 条记录。')))

    def show_history(self):
        dialog=QDialog(self)
        dialog.setWindowTitle('操作记录')
        dialog.resize(1000,620)
        layout=QVBoxLayout(dialog)
        label=QLabel('正在读取操作记录…')
        layout.addWidget(label)
        model=TableModel([('time','时间'),('state','状态'),('moved','成功'),('failed','失败'),('root','目标位置')])
        table=table_view(model)
        layout.addWidget(table,1)
        footer=QHBoxLayout()
        def current():
            rows=table.selectionModel().selectedRows()
            return model.rows[rows[0].row()]['record'] if rows else None
        footer.addWidget(button('检查未完成任务',lambda:self.check_interrupted(lambda _:self.load_history(model,label))))
        footer.addStretch()
        footer.addWidget(button('查看明细',lambda:self.show_record(current()) if current() else None))
        footer.addWidget(button('重试未处理项',lambda:self.retry_record(current()) if current() else None))
        footer.addWidget(button('撤销整批',lambda:self.undo_record(current()) if current() else None))
        layout.addLayout(footer)
        self.history_dialog=dialog
        self.history_model=model
        self.load_history(model,label)
        dialog.show()

    def load_history(self,model,label):
        def ready(records):
            rows=[]
            for record in records:
                rows.append({'time':record['time'].replace('T',' '),'state':'处理中' if record['id']==self.engine.active_id else TASK_LABELS.get(self.engine.task_status(record),''),
                             'moved':sum(i['status']=='moved' for i in record['items']),'failed':sum(i['status']=='failed' for i in record['items']),
                             'root':record['root'],'record':record})
            model.replace(rows)
            label.setText(f'{len(records)} 条记录；重试沿用原目标，不覆盖已有文件。')
        self.job(self.engine.history,ready)

    def show_record(self,record):
        dialog=QDialog(self)
        dialog.setWindowTitle('逐项结果')
        dialog.resize(1100,600)
        layout=QVBoxLayout(dialog)
        hint=QLabel('选择文件可单独撤销或重试。失效路径和内容变化会保留文件并说明原因。')
        hint.setWordWrap(True)
        layout.addWidget(hint)
        rows=[dict(item,result=ITEM_LABELS.get(item['status'],item['status']),item_index=i) for i,item in enumerate(record['items'])]
        rows += [{'result':'已跳过','source':item['source'],'target':'','error':item['reason'],'item_index':None} for item in record.get('skipped_items',[])]
        model=TableModel([('result','结果'),('source','原位置'),('target','目的地'),('error','说明')],rows)
        table=table_view(model)
        table.setColumnWidth(1,340)
        table.setColumnWidth(2,340)
        layout.addWidget(table,1)
        footer=QHBoxLayout()
        def selected():
            return {model.rows[i.row()]['item_index'] for i in table.selectionModel().selectedRows() if model.rows[i.row()]['item_index'] is not None}
        footer.addStretch()
        footer.addWidget(button('重试所选',lambda:self.retry_record(record,selected()) if selected() else None))
        footer.addWidget(button('撤销所选',lambda:self.undo_record(record,selected()) if selected() else None))
        layout.addLayout(footer)
        self.record_dialog=dialog
        self.record_model=model
        dialog.show()

    def show_watchers(self):
        dialog=QDialog(self)
        dialog.setWindowTitle('自动监视')
        dialog.resize(1050,570)
        layout=QVBoxLayout(dialog)
        hint=QLabel('新增来源默认先提供整理建议。软件运行期间检查来源当前层级；撤销的路径会持续排除。')
        hint.setWordWrap(True)
        layout.addWidget(hint)
        model=TableModel([('state','状态'),('source','来源'),('target','归档资料库'),('scope','范围'),('mode_label','方式'),('suggested','建议数'),('excluded','撤销排除')])
        table=table_view(model)
        table.setColumnWidth(1,340)
        layout.addWidget(table,1)
        def redraw():
            profiles={p['id']:p['name'] for p in self.registry.profiles}
            for watch in self.watches:
                paths=self.suggestions.get(watch['id'],[])
                self.suggestions[watch['id']]=[p for p in paths if Path(p).is_file() and path_key(p) not in watch.get('excluded',[])]
            model.replace([dict(w,state='运行中' if w.get('enabled') else '已暂停',target=profiles.get(w['profile_id'],'目标不存在'),scope='仅新文件' if w.get('new_only') else '包含已有',mode_label='建议' if w.get('mode','auto')=='suggest' else '自动',suggested=len(self.suggestions.get(w['id'],[])),excluded=len(w.get('excluded',[]))) for w in self.watches])
        def selected():
            rows=table.selectionModel().selectedRows()
            return rows[0].row() if rows else None
        options=QHBoxLayout()
        target=QComboBox()
        for p in self.registry.profiles:
            target.addItem(p['name'],p['id'])
        index=target.findData(self.target.currentData())
        if index>=0:
            target.setCurrentIndex(index)
        options.addWidget(QLabel('归档目标'))
        options.addWidget(target,1)
        include=QCheckBox('同时处理已有文件')
        options.addWidget(include)
        mode=QComboBox()
        mode.addItem('先给出建议','suggest')
        mode.addItem('自动执行','auto')
        options.addWidget(mode)
        layout.addLayout(options)
        def commit(updated):
            if not self.configuration_allowed():
                return
            def save():
                self.watch_store.save_watches(updated)
                self.watches=updated
            self.configuration_job(save,lambda _:redraw())
        def add():
            if not self.configuration_allowed():
                return
            profile=next((copy.deepcopy(p) for p in self.registry.profiles if p['id']==target.currentData()),None)
            if not profile:
                QMessageBox.information(self,'选择目标','请先新增归档资料库。')
                return
            chosen=QFileDialog.getExistingDirectory(dialog,'选择监视来源')
            if not chosen:
                return
            new_only=not include.isChecked()
            selected_mode=mode.currentData()
            def create():
                raw=Path(chosen)
                if raw.is_symlink() or getattr(raw,'is_junction',lambda:False)():
                    raise ValueError('不能监视目录链接。')
                source=raw.resolve(strict=True)
                destination=Path(profile['path']).resolve(strict=True)
                if source==destination or source.is_relative_to(destination) or destination.is_relative_to(source):
                    raise ValueError('来源和目标不能相同或互相包含。')
                if any(path_key(w['source'])==path_key(source) for w in self.watches):
                    raise ValueError('这个来源已存在监视，请先移除旧监视再更换目标。')
                watch={'id':uuid.uuid4().hex,'source':str(source),'profile_id':profile['id'],'enabled':True,'new_only':new_only,'mode':selected_mode,
                       'baseline':WatchScanner.baseline(source) if new_only else {},'excluded':[]}
                self.watch_store.save_watches(self.watches+[watch])
                self.watches.append(watch)
            self.configuration_job(create,lambda _:redraw())
        def toggle():
            index=selected()
            if index is not None:
                updated=copy.deepcopy(self.watches)
                updated[index]['enabled']=not updated[index].get('enabled')
                commit(updated)
        def remove():
            index=selected()
            if index is not None:
                updated=copy.deepcopy(self.watches)
                updated.pop(index)
                commit(updated)
        def change_mode():
            index=selected()
            if index is not None:
                updated=copy.deepcopy(self.watches)
                updated[index]['mode']=mode.currentData()
                self.suggestions.pop(updated[index]['id'],None)
                commit(updated)
        def preview_suggestions():
            index=selected()
            if index is None:
                return
            watch=self.watches[index]
            paths=list(self.suggestions.get(watch['id'],[]))
            profile=next((copy.deepcopy(p) for p in self.registry.profiles if p['id']==watch['profile_id']),None)
            if not paths or not profile:
                QMessageBox.information(dialog,'整理建议','该来源目前没有待查看的建议。')
                return
            def show(preview):
                self.show_plan(preview)
            self.job(lambda:import_plan(profile,[p for p in paths if Path(p).is_file()]),show)
        def release():
            index=selected()
            if index is not None and self.watches[index].get('excluded'):
                if QMessageBox.question(dialog,'解除撤销排除','这些路径将重新受自动监视处理，是否解除？')==QMessageBox.Yes:
                    updated=copy.deepcopy(self.watches)
                    updated[index]['excluded']=[]
                    commit(updated)
        footer=QHBoxLayout()
        footer.addWidget(button('添加来源',add,True))
        footer.addWidget(button('暂停 / 启用',toggle))
        footer.addWidget(button('应用所选方式',change_mode))
        footer.addWidget(button('查看建议',preview_suggestions))
        footer.addWidget(button('暂停全部',self.pause_all_watches))
        footer.addWidget(button('移除监视',remove))
        footer.addWidget(button('解除撤销排除',release))
        footer.addStretch()
        layout.addLayout(footer)
        redraw()
        self.watch_dialog=dialog
        self.watch_model=model
        self.watch_redraw=redraw
        dialog.show()

    def watch_tick(self):
        if self.active_control or self.configuring or self.watch_scanning or not self.watches or QApplication.activeModalWidget():
            return
        profiles={p['id']:copy.deepcopy(p) for p in self.registry.profiles}
        snapshot=copy.deepcopy([w for w in self.watches if w['profile_id'] in profiles])
        self.watch_scanning=True
        def ready(result):
            self.watch_scanning=False
            result,offline=result
            if offline:
                self.statusBar().showMessage(f'{offline} 个归档目标暂不可用，连接恢复后将继续检查。')
            if not result or self.active_control or self.configuring:
                return
            watch,paths=result
            current=next((w for w in self.watches if w['id']==watch['id']),None)
            if current!=watch or not current.get('enabled'):
                return
            profile=next((p for p in self.registry.profiles if p['id']==watch['profile_id']),None)
            if not profile or profile!=profiles[watch['profile_id']]:
                return
            self.watch_scanner.mark_attempted(watch,paths)
            if watch.get('mode','auto')=='suggest':
                items=self.suggestions.setdefault(watch['id'],[])
                known={path_key(p) for p in items}
                added=[p for p in paths if path_key(p) not in known]
                items.extend(added)
                self.statusBar().showMessage(f'发现 {len(items)} 个整理建议，可在自动分类窗口查看。')
                if added and self.tray and not self.isVisible():
                    self.tray.showMessage('归序发现整理建议',f'{len(added)} 个文件等待查看。')
                if hasattr(self,'watch_dialog') and self.watch_dialog.isVisible():
                    self.watch_redraw()
                return
            def execute(control,progress,phase):
                preview=import_plan(profile,paths)
                self.catalog.annotate_plan(preview)
                record=self.engine.execute(preview,progress,control,phase)
                self.catalog.apply_record(record)
                return record
            self.run_operation('自动归档',execute,self.plan_completed,watch['id'])
        def failure(text):
            self.watch_scanning=False
            self.statusBar().showMessage('监视检查未完成：'+text)
        def scan():
            available=[w for w in snapshot if Path(profiles[w['profile_id']]['path']).is_dir()]
            return self.watch_scanner.ready(available),len(snapshot)-len(available)
        self.job(scan,ready,failure)

    def pause_all_watches(self):
        if self.configuring:
            QMessageBox.information(self,'正在处理','请等待当前设置保存完成。')
            return
        if self.active_control and self.active_watch_id:
            self.cancel_task()
        updated=copy.deepcopy(self.watches)
        for watch in updated:
            watch['enabled']=False
        try:
            self.watch_store.save_watches(updated)
            self.watches=updated
        except OSError as exc:
            self.notify('暂停设置未保存：'+str(exc))
            return
        if hasattr(self,'watch_dialog') and self.watch_dialog.isVisible():
            self.watch_redraw()
        self.statusBar().showMessage('所有自动分类来源已暂停。')

    def setup_tray(self):
        self.tray=None
        if not QSystemTrayIcon.isSystemTrayAvailable():
            self.tray_button.hide()
            return
        self.tray=QSystemTrayIcon(self.windowIcon(),self)
        self.tray.setToolTip('归序 · 文件管理助手')
        menu=QMenu(self)
        menu.addAction('显示归序',self.show_from_tray)
        menu.addAction('自动分类与建议',lambda:(self.show_from_tray(),self.show_watchers()))
        menu.addAction('暂停全部自动分类',self.pause_all_watches)
        menu.addSeparator()
        menu.addAction('退出归序',self.exit_from_tray)
        self.tray.setContextMenu(menu)
        self.tray.activated.connect(lambda reason:self.show_from_tray() if reason==QSystemTrayIcon.DoubleClick else None)
        self.tray.show()

    def hide_to_tray(self):
        if self.tray and self.tray.isVisible():
            self.hide()
            self.tray.showMessage('归序仍在运行','双击托盘图标可返回工作台。')

    def show_from_tray(self):
        self.showNormal()
        self.raise_()
        self.activateWindow()

    def exit_from_tray(self):
        if self.close():
            QApplication.quit()

    def closeEvent(self,event):
        if self.active_control or self.configuring:
            QMessageBox.information(self,'正在处理','请等待当前文件任务结束，或先取消任务。')
            event.ignore()
            return
        self.closing=True
        self.stop.set()
        self.watch_timer.stop()
        self.query_timer.stop()
        self.preview_timer.stop()
        if not self.pool.waitForDone(5000):
            self.closing=False
            self.statusBar().showMessage('正在结束后台读取，请稍后再次关闭。')
            event.ignore()
            return
        self.save_session()
        if self.tray:
            self.tray.hide()
        self.instance_lock.release()
        event.accept()

    def show_about(self):
        dialog=QDialog(self)
        dialog.setWindowTitle('关于归序')
        dialog.resize(600,380)
        layout=QVBoxLayout(dialog)
        text=QPlainTextEdit()
        text.setReadOnly(True)
        text.setPlainText(f'归序 · Orderly Files {APP_VERSION}\n\n'
            '本地资料库浏览、搜索、预览、整理与恢复。\n'
            '软件源码：MIT License，版权信息见项目 LICENSE。\n\n'
            'Qt / PySide6 6.10.2：The Qt Company Ltd. 及相关贡献者。\n'
            '本程序使用 Qt for Python 的开源组件，Qt / PySide6 相关许可包括 LGPL v3。\n'
            'Python、Pillow、tkinterdnd2 及打包组件遵循各自许可证。\n'
            '完整许可、组件归属及对应源码地址见随包“第三方许可”。\n'
            '资料索引和标签保存在本机用户数据目录，不改动文件内容。')
        layout.addWidget(text,1)
        def open_notices():
            import sys
            folder=Path(sys.executable).parent/'第三方许可' if getattr(sys,'frozen',False) else Path(__file__).parent/'third_party'/'qt-notices'
            QDesktopServices.openUrl(QUrl.fromLocalFile(str(folder)))
        layout.addWidget(button('打开许可证目录',open_notices))
        self.about_dialog=dialog
        dialog.show()

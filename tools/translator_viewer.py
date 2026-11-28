"""Offline companion for RF In-Game Translator. Never reads plugin configuration."""
import hashlib
import contextlib
import uuid
import json
import os
import re
import subprocess
from collections import Counter
from pathlib import Path
import tempfile
import tkinter as tk
from tkinter import filedialog, messagebox, ttk

HERE = Path(__file__).resolve().parent
SETTINGS = HERE / 'translator_viewer_settings.json'
DEFAULT_GAME = Path(r'C:\steam\steamapps\common\Ravenfield')
DEFAULT_PROMPT = DEFAULT_GAME / 'BepInEx' / 'plugins' / 'RFInGameTranslator' / 'translation_prompt.txt'
DEFAULT_CACHE = DEFAULT_PROMPT.parent / 'RFTranslatorCache'


def digest(data):
    return hashlib.sha256(data).digest()


def read_cache(path):
    with open(path, 'r', encoding='utf-8-sig') as f:
        data = json.load(f)
    if not isinstance(data, dict) or data.get('version') != 1 or not isinstance(data.get('entries'), list):
        raise ValueError('不支持的缓存格式（需要 version=1 和 entries 数组）')
    result = []
    for item in data['entries']:
        if not isinstance(item, dict) or not isinstance(item.get('source'), str) or not isinstance(item.get('translation'), str):
            raise ValueError('缓存条目格式错误')
        result.append((item['source'], item['translation']))
    return result


def validate_translation(source, result, max_units=1000):
    if not result.strip() or len(result.encode('utf-16-le')) // 2 > max_units or '<script' in result.lower():
        raise ValueError('译文为空、超过 %d UTF-16 单位或包含 script 标签' % max_units)
    # Check both the plugin's exact matcher and a stricter full %NAME% matcher.
    pattern = r'<[^>]*>|\{[^{}]+\}|%(?:\d+\$)?[-+0-9.]*[a-zA-Z]|%\w+%|\$\w+'
    if Counter(re.findall(r'%\w+%', source)) != Counter(re.findall(r'%\w+%', result)):
        raise ValueError('百分号占位符与原文不一致')
    if Counter(re.findall(pattern, source)) != Counter(re.findall(pattern, result)):
        raise ValueError('占位符或标签与原文不一致')
    if '?' not in source and '？' not in source and ('?' in result or '？' in result):
        raise ValueError('原文没有问号，译文不能添加问号')
    compact = lambda s: re.sub(r'\s+', '', s)
    for phrase in ('不是Ravenfield游戏文本', '不是Ravenfield的游戏文本', '无法按照指定任务翻译', '无法按指定任务翻译', '请提供游戏内文本', '请提供游戏文本', '请提供需要翻译', '请提供要翻译', '无法翻译此文本', '无法进行翻译'):
        if phrase.lower() in compact(result).lower() and phrase.lower() not in compact(source).lower():
            raise ValueError('译文包含插件禁止的提示语')


def ensure_game_closed():
    result = subprocess.run(['tasklist', '/FO', 'CSV', '/NH'], capture_output=True, timeout=10, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    if result.returncode != 0:
        raise ValueError('无法检查游戏进程，拒绝保存')
    import csv
    rows = list(csv.reader(result.stdout.decode('utf-8', errors='replace').splitlines()))
    if not rows:
        raise ValueError('无法确认游戏进程状态，拒绝保存')
    if any(len(row) < 2 for row in rows):
        raise ValueError('进程列表格式异常，拒绝保存')
    if any(row[0].strip().lower().startswith('ravenfield') and row[0].strip().lower().endswith('.exe') for row in rows):
        raise ValueError('检测到 Ravenfield 进程，请先关闭游戏')


MAX_CACHE_BYTES = 16 * 1024 * 1024
OFFLINE_SOURCE_UNITS = 12000
OFFLINE_TRANSLATION_UNITS = 24000
OFFLINE_FORMAT = 'rf-offline-translations-v1'
EXAMPLE_PROMPT = '''你是 Ravenfield 游戏本地化译者。请翻译 JSON 中 entries 每项的 translation，source 和其他字段必须原样保留；不要增删条目、修改原文或改变格式。原文中的所有占位符（如 {0}、%s、%PLAYER%）、富文本标签和数字必须原样保留。原文没有问号时不要新增问号。仅输出完整 JSON，不要附加说明。文件可能包含敏感游戏文本，请自行决定是否分享。\n示例：原文为 {"source":"Hello {0}","translation":""}，译后为 {"source":"Hello {0}","translation":"你好 {0}"}。示例不是待翻译内容；实际处理时必须保留文件中的 format、cache_sha256 和全部 entries。\n'''


def strict_json(raw):
    def unique(pairs):
        obj = {}
        for key, value in pairs:
            if key in obj:
                raise ValueError('JSON 对象含重复键：' + key)
            obj[key] = value
        return obj
    return json.loads(raw.decode('utf-8-sig'), object_pairs_hook=unique,
                      parse_constant=lambda x: (_ for _ in ()).throw(ValueError('JSON 含非法数值：' + x)))


def checked_cache(raw, max_source_units=OFFLINE_SOURCE_UNITS):
    if len(raw) > MAX_CACHE_BYTES:
        raise ValueError('缓存超过插件 16 MiB 限制')
    data = strict_json(raw)
    if not isinstance(data, dict) or type(data.get('version')) is not int or data['version'] != 1 or not isinstance(data.get('entries'), list):
        raise ValueError('不支持的缓存格式')
    keys = set()
    for item in data['entries']:
        if not isinstance(item, dict) or not isinstance(item.get('source'), str) or not isinstance(item.get('translation'), str):
            raise ValueError('缓存条目格式错误')
        source = item['source']
        if not source.strip() or len(source.encode('utf-16-le')) // 2 > max_source_units or source in keys:
            raise ValueError('缓存原文为空、过长或重复，拒绝操作')
        keys.add(source)
    return data


def checked_offline(raw):
    data = checked_cache(raw)
    if len(data['entries']) > 10000:
        raise ValueError('离线缓存超过插件 10000 条限制')
    for index, entry in enumerate(data['entries']):
        try:
            validate_translation(entry['source'], entry['translation'], OFFLINE_TRANSLATION_UNITS)
        except ValueError as exc:
            raise ValueError('离线缓存第 %d 条无效：%s' % (index + 1, exc)) from exc
    return data


def export_document(raw):
    data = checked_cache(raw)
    return {'format': OFFLINE_FORMAT, 'cache_sha256': hashlib.sha256(raw).hexdigest(),
            'entries': [{'source': e['source'], 'translation': e['translation']} for e in data['entries']]}


def import_document(raw, document, target_raw=None, offline=True):
    data = checked_cache(raw)
    doc = strict_json(document)
    if not isinstance(doc, dict) or set(doc) != {'format', 'cache_sha256', 'entries'} or doc['format'] != OFFLINE_FORMAT:
        raise ValueError('导入文件格式不正确；请使用本工具导出的 JSON')
    if doc['cache_sha256'] != hashlib.sha256(raw).hexdigest():
        raise ValueError('缓存与导出时不一致，请重新导出')
    if not isinstance(doc['entries'], list):
        raise ValueError('entries 必须是数组')
    changes = {}
    for item in doc['entries']:
        if not isinstance(item, dict) or set(item) != {'source', 'translation'} or not isinstance(item['source'], str) or not isinstance(item['translation'], str):
            raise ValueError('导入条目必须仅含字符串 source 和 translation')
        source, translation = item['source'], item['translation']
        if source in changes:
            raise ValueError('导入原文重复')
        changes[source] = translation
    if set(changes) != {e['source'] for e in data['entries']}:
        raise ValueError('原文键不完全一致（缺失、多余或已修改），拒绝导入')
    target = checked_cache(target_raw) if target_raw is not None else data
    target_entries = {e['source']: e for e in target['entries']}
    for source, translation in changes.items():
        if not translation.strip():
            raise ValueError('存在空译文，不能写入缓存')
        validate_translation(source, translation, OFFLINE_TRANSLATION_UNITS if offline else 1000)
        if not offline and len(source.encode('utf-16-le')) // 2 > 500:
            raise ValueError('在线缓存原文超过 500 UTF-16 单位')
        if source in target_entries:
            target_entries[source]['translation'] = translation
        else:
            target['entries'].append({'source': source, 'translation': translation})
    encoded = json.dumps(target, ensure_ascii=False, indent=2, allow_nan=False).encode('utf-8')
    if offline:
        checked_offline(encoded)
    else:
        checked_cache(encoded, 500)
    return encoded


@contextlib.contextmanager
def cache_lock(path):
    lock = path.with_name(path.name + '.viewer.lock')
    try:
        fd = os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError:
        raise ValueError('缓存正由另一个查看器操作；若程序异常退出，请确认无其他查看器后手动删除锁文件：' + str(lock))
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as f:
            f.write('pid=%s\n' % os.getpid())
        yield
    finally:
        lock.unlink()


def create_offline_cache(path, new_raw):
    if path.name.lower() != 'offline.json' or path.parent.name.lower() != 'rftranslatorcache':
        raise ValueError('新建目标必须为 RFTranslatorCache/offline.json')
    checked_offline(new_raw)
    path.parent.mkdir(parents=True, exist_ok=True)
    with cache_lock(path):
        ensure_game_closed()
        fd, temp = tempfile.mkstemp(prefix='.rf_cache_', suffix='.tmp', dir=str(path.parent))
        try:
            with os.fdopen(fd, 'wb') as f:
                f.write(new_raw); f.flush(); os.fsync(f.fileno())
            ensure_game_closed()
            # Hard-link creation is atomic and fails if another writer created the target.
            os.link(temp, path)
        finally:
            if os.path.exists(temp): os.unlink(temp)


def commit_cache(path, expected_hash, new_raw):
    # Cooperative lock serializes viewer instances; the plugin itself does not honor it.
    with cache_lock(path):
        ensure_game_closed()
        raw = path.read_bytes()
        if digest(raw) != expected_hash:
            raise ValueError('缓存已发生变化；未覆盖，请重新读取和导出')
        checked_cache(raw)
        if path.name.lower() == 'offline.json':
            checked_offline(new_raw)
        else:
            checked_cache(new_raw, 500)
        backup = path.with_name(path.name + '.viewer.' + uuid.uuid4().hex + '.bak')
        with backup.open('xb') as f:
            f.write(raw); f.flush(); os.fsync(f.fileno())
        fd, temp = tempfile.mkstemp(prefix='.rf_cache_', suffix='.tmp', dir=str(path.parent))
        try:
            with os.fdopen(fd, 'wb') as f:
                f.write(new_raw); f.flush(); os.fsync(f.fileno())
            ensure_game_closed()
            if digest(path.read_bytes()) != expected_hash:
                raise ValueError('保存期间缓存已变化；未覆盖')
            os.replace(temp, path)
        finally:
            if os.path.exists(temp): os.unlink(temp)
        return backup


class App(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title('RF 翻译外置查看器（离线）')
        self.geometry('1050x750')
        self.minsize(760, 520)
        settings = {}
        try:
            settings = json.loads(SETTINGS.read_text(encoding='utf-8'))
            if not isinstance(settings, dict):
                settings = {}
        except (OSError, ValueError):
            pass
        self.prompt_path = tk.StringVar(value=str(settings.get('prompt_path', DEFAULT_PROMPT)))
        self.cache_dir = tk.StringVar(value=str(settings.get('cache_dir', DEFAULT_CACHE)))
        self.cache_file = tk.StringVar()
        self.prompt_status = tk.StringVar(value='请选择实际部署的提示词文件，再点击读取。')
        self.cache_status = tk.StringVar(value='')
        self.loaded_path = None
        self.loaded_hash = None
        self.cache_signature = None
        self.rows = []
        self.cache_hash = None
        self.create_ui()
        self.refresh_cache()

    def create_ui(self):
        tabs = ttk.Notebook(self)
        tabs.pack(fill='both', expand=True, padx=8, pady=8)
        prompt = ttk.Frame(tabs, padding=8)
        cache = ttk.Frame(tabs, padding=8)
        tabs.add(prompt, text='提示词（可编辑）')
        tabs.add(cache, text='翻译缓存（退出游戏后编辑）')
        row = ttk.Frame(prompt); row.pack(fill='x')
        ttk.Label(row, text='部署文件：').pack(side='left')
        ttk.Entry(row, textvariable=self.prompt_path).pack(side='left', fill='x', expand=True)
        ttk.Button(row, text='选择文件', command=self.choose_prompt).pack(side='left', padx=3)
        ttk.Button(row, text='读取', command=self.load_prompt).pack(side='left')
        ttk.Label(prompt, text='注意：请选择游戏 BepInEx/plugins 中实际部署的文件；保存前会检查外部更改。').pack(anchor='w', pady=5)
        self.editor = tk.Text(prompt, wrap='word', undo=True)
        self.editor.pack(fill='both', expand=True)
        row = ttk.Frame(prompt); row.pack(fill='x', pady=5)
        ttk.Button(row, text='保存提示词', command=self.save_prompt).pack(side='left')
        ttk.Label(row, textvariable=self.prompt_status, wraplength=800).pack(side='left', padx=8)
        row = ttk.Frame(cache); row.pack(fill='x')
        ttk.Label(row, text='缓存目录：').pack(side='left')
        ttk.Entry(row, textvariable=self.cache_dir).pack(side='left', fill='x', expand=True)
        ttk.Button(row, text='选择目录', command=self.choose_cache).pack(side='left', padx=3)
        ttk.Button(row, text='刷新', command=lambda: self.refresh_cache(force=True, schedule=False)).pack(side='left')
        row = ttk.Frame(cache); row.pack(fill='x', pady=5)
        ttk.Label(row, text='缓存文件：').pack(side='left')
        self.combo = ttk.Combobox(row, textvariable=self.cache_file, state='readonly')
        self.combo.pack(side='left', fill='x', expand=True)
        self.combo.bind('<<ComboboxSelected>>', lambda e: self.refresh_cache(force=True, schedule=False))
        ttk.Label(cache, text='每 3 秒自动刷新磁盘文件；仅插件启用缓存持久化并保存后才有新数据。已有文件不代表当前已启用。\n缓存为明文，可能含敏感内容；仅关闭游戏后可保存译文，保存期间请勿启动游戏。进程检测不能消除所有竞态。').pack(anchor='w')
        ttk.Label(cache, textvariable=self.cache_status, wraplength=950).pack(anchor='w', pady=4)
        self.tree = ttk.Treeview(cache, columns=('source', 'translation'), show='headings', selectmode='browse')
        self.tree.heading('source', text='原文'); self.tree.heading('translation', text='译文')
        self.tree.column('source', width=450); self.tree.column('translation', width=450)
        scroll = ttk.Scrollbar(cache, orient='vertical', command=self.tree.yview)
        self.tree.configure(yscrollcommand=scroll.set)
        scroll.pack(side='right', fill='y'); self.tree.pack(fill='both', expand=True)
        self.tree.bind('<<TreeviewSelect>>', self.show_selected)
        details = ttk.Frame(cache); details.pack(fill='both', expand=True, pady=5)
        self.source_text = tk.Text(details, height=5, wrap='word'); self.source_text.pack(side='left', fill='both', expand=True, padx=(0, 3))
        self.translation_text = tk.Text(details, height=5, wrap='word'); self.translation_text.pack(side='left', fill='both', expand=True)
        self.source_text.configure(state='disabled')
        actions = ttk.Frame(cache); actions.pack(fill='x')
        ttk.Button(actions, text='导出原文和译文 JSON', command=self.export_translations).pack(side='left')
        ttk.Button(actions, text='导出例文提示词', command=self.export_example_prompt).pack(side='left', padx=4)
        ttk.Button(actions, text='导入译文 JSON（先退出游戏）', command=self.import_translations).pack(side='left')
        ttk.Button(actions, text='保存选中译文（先退出游戏）', command=self.save_translation).pack(side='right')

    def store_settings(self):
        try:
            # Only paths are stored; never load or copy the plugin's secret-bearing config.
            content = json.dumps({'prompt_path': self.prompt_path.get(), 'cache_dir': self.cache_dir.get()}, ensure_ascii=False, indent=2)
            SETTINGS.write_text(content, encoding='utf-8')
        except OSError as exc:
            messagebox.showwarning('路径未保存', '路径设置无法保存：' + str(exc))

    def choose_prompt(self):
        path = filedialog.askopenfilename(title='选择实际部署的 translation_prompt.txt', filetypes=[('文本文件', '*.txt'), ('所有文件', '*')])
        if path:
            self.prompt_path.set(path); self.store_settings(); self.load_prompt()

    def choose_cache(self):
        path = filedialog.askdirectory(title='选择 RFTranslatorCache 文件夹')
        if path:
            self.cache_dir.set(path); self.cache_file.set(''); self.store_settings(); self.refresh_cache(force=True, schedule=False)

    def load_prompt(self):
        if self.loaded_path and self.editor.edit_modified() and not messagebox.askyesno('未保存的更改', '编辑区有未保存内容，确定丢弃并重新读取吗？'):
            return
        try:
            path = Path(self.prompt_path.get()).resolve(strict=True)
            if path.name.lower() != 'translation_prompt.txt':
                raise ValueError('请选择名为 translation_prompt.txt 的文件')
            raw = path.read_bytes(); text = raw.decode('utf-8-sig')
        except (OSError, UnicodeError, ValueError) as exc:
            messagebox.showerror('读取失败', str(exc)); return
        self.loaded_path, self.loaded_hash = path, digest(raw)
        self.bom = raw.startswith(b'\xef\xbb\xbf')
        self.newline = '\r\n' if b'\r\n' in raw else '\n'
        self.editor.delete('1.0', 'end'); self.editor.insert('1.0', text)
        self.editor.edit_modified(False)
        self.prompt_status.set('已读取：' + str(path))
        self.store_settings()

    def save_prompt(self):
        try:
            path = Path(self.prompt_path.get()).resolve(strict=True)
            if path != self.loaded_path:
                raise ValueError('路径已更改，请先读取所选文件')
            if digest(path.read_bytes()) != self.loaded_hash:
                raise ValueError('磁盘文件已被其他程序修改；未覆盖，请先备份编辑内容并重新读取')
            text = self.editor.get('1.0', 'end-1c').replace('\r\n', '\n').replace('\n', self.newline)
            raw = (b'\xef\xbb\xbf' if self.bom else b'') + text.encode('utf-8')
            # Exclusive backup protects existing files; temporary file is in same directory.
            backup = path.with_name(path.name + '.viewer.bak')
            if not backup.exists():
                with backup.open('xb') as f:
                    f.write(path.read_bytes())
            fd, temporary = tempfile.mkstemp(prefix='.rf_prompt_', suffix='.tmp', dir=str(path.parent))
            try:
                with os.fdopen(fd, 'wb') as f:
                    f.write(raw); f.flush(); os.fsync(f.fileno())
                if digest(path.read_bytes()) != self.loaded_hash:
                    raise ValueError('保存期间磁盘文件发生变化；未覆盖')
                os.replace(temporary, path)
            finally:
                if os.path.exists(temporary): os.unlink(temporary)
            self.loaded_hash = digest(raw); self.editor.edit_modified(False)
            self.prompt_status.set('已保存；首次备份：' + str(backup))
        except (OSError, UnicodeError, ValueError) as exc:
            messagebox.showerror('保存失败', str(exc))

    def refresh_cache(self, force=False, schedule=True):
        try:
            directory = Path(self.cache_dir.get())
            files = sorted((p.name for p in directory.glob('*.json') if p.is_file()), key=str.casefold)
            self.combo['values'] = files
            selected = self.cache_file.get()
            if selected not in files:
                selected = files[0] if files else ''
                self.cache_file.set(selected); force = True
            if not selected:
                self.rows = []; self.clear_rows()
                self.cache_status.set('未找到缓存。请检查目录；启用插件持久化并产生翻译后才会写入。')
                self.cache_signature = None
            else:
                path = directory / selected
                stat = path.stat(); signature = (str(path.resolve()), stat.st_mtime_ns, stat.st_size)
                if force or signature != self.cache_signature:
                    raw = path.read_bytes()
                    rows = read_cache(path)
                    if digest(path.read_bytes()) != digest(raw):
                        raise ValueError('读取期间缓存变化，等待刷新')
                    self.cache_hash = digest(raw)
                    self.rows = rows; self.clear_rows()
                    for index, (source, translation) in enumerate(rows):
                        self.tree.insert('', 'end', iid=str(index), values=(source, translation))
                    self.cache_signature = signature
                    self.cache_status.set('已读取 %d 条；文件可能属于不同配置，列表可切换。' % len(rows))
        except (OSError, ValueError, UnicodeError) as exc:
            self.cache_status.set('缓存读取失败（文件可能正在写入，将自动重试）：' + str(exc))
            self.cache_signature = None
        finally:
            if schedule: self.after(3000, self.refresh_cache)

    def clear_rows(self):
        self.tree.delete(*self.tree.get_children())
        for widget in (self.source_text, self.translation_text):
            widget.configure(state='normal'); widget.delete('1.0', 'end'); widget.configure(state='disabled')

    def show_selected(self, event=None):
        selected = self.tree.selection()
        if not selected: return
        index = int(selected[0])
        if index >= len(self.rows): return
        for widget, value in zip((self.source_text, self.translation_text), self.rows[index]):
            widget.configure(state='normal'); widget.delete('1.0', 'end'); widget.insert('1.0', value)
            if widget is self.source_text: widget.configure(state='disabled')

    def current_cache(self):
        path = Path(self.cache_dir.get()) / self.cache_file.get()
        if not self.cache_file.get() or not self.cache_signature or str(path.resolve()) != self.cache_signature[0]:
            raise ValueError('缓存路径已更改，请先刷新')
        raw = path.read_bytes()
        if digest(raw) != self.cache_hash:
            raise ValueError('缓存已变化，请先刷新')
        return path, raw

    def export_translations(self):
        try:
            source = filedialog.askopenfilename(title='选择缓存 JSON 或插件旁 RFTranslatorPending.json（明文）', initialdir=self.cache_dir.get(), filetypes=[('JSON', '*.json')])
            if not source: return
            path = Path(source).resolve(strict=True)
            raw = path.read_bytes()
            document = export_document(raw)
            destination = filedialog.asksaveasfilename(title='导出原文和译文（明文）', defaultextension='.json', filetypes=[('JSON', '*.json')])
            if not destination: return
            target = Path(destination)
            if target.resolve() == path.resolve() or target.resolve() == SETTINGS.resolve():
                raise ValueError('不能覆盖缓存或查看器设置')
            # Exclusive creation prevents accidental overwrite of any file.
            with target.open('x', encoding='utf-8', newline='\n') as f:
                json.dump(document, f, ensure_ascii=False, indent=2)
            messagebox.showinfo('导出完成', '已导出明文 JSON；请注意隐私。')
        except (OSError, ValueError, UnicodeError) as exc:
            messagebox.showerror('导出失败', str(exc))

    def export_example_prompt(self):
        try:
            destination = filedialog.asksaveasfilename(title='保存示例提示词', defaultextension='.txt', filetypes=[('文本文件', '*.txt')])
            if not destination: return
            with Path(destination).open('x', encoding='utf-8', newline='\n') as f:
                f.write(EXAMPLE_PROMPT)
            messagebox.showinfo('导出完成', '已保存示例提示词。')
        except (OSError, ValueError, UnicodeError) as exc:
            messagebox.showerror('导出失败', str(exc))

    def import_translations(self):
        try:
            source_path = filedialog.askopenfilename(title='选择导出时使用的原始缓存或 RFTranslatorPending.json', initialdir=self.cache_dir.get(), filetypes=[('JSON', '*.json')])
            if not source_path: return
            origin = Path(source_path).resolve(strict=True)
            raw = origin.read_bytes()
            source = filedialog.askopenfilename(title='选择离线翻译 JSON', filetypes=[('JSON', '*.json'), ('所有文件', '*')])
            if not source: return
            incoming = Path(source).read_bytes()
            if len(incoming) > MAX_CACHE_BYTES * 2:
                raise ValueError('导入文件过大')
            if messagebox.askyesno('目标缓存', '导入固定离线缓存 offline.json？选择“否”可选择已有的其他缓存。'):
                path = Path(self.cache_dir.get()).resolve() / 'offline.json'
                if path.parent.name.lower() != 'rftranslatorcache':
                    raise ValueError('缓存目录必须是插件旁的 RFTranslatorCache，请先选择正确目录')
                expected = origin.parent / 'RFTranslatorCache' / 'offline.json' if origin.name.lower() == 'rftranslatorpending.json' else None
                if expected is not None and path != expected.resolve():
                    raise ValueError('缓存目录与待译文件所属插件目录不一致。请先选择：' + str(expected.parent))
                if not messagebox.askyesno('确认离线缓存位置', '将写入：\n' + str(path) + '\n\n请确认这是实际运行的插件旁 RFTranslatorCache；选错目录游戏将无法读取。继续吗？'):
                    return
                target_raw = path.read_bytes() if path.exists() else None
            else:
                target_path = filedialog.askopenfilename(title='选择要合并到的实际缓存文件', initialdir=self.cache_dir.get(), filetypes=[('JSON', '*.json')])
                if not target_path: return
                path = Path(target_path).resolve(strict=True)
                if path.name.lower() == 'rftranslatorpending.json':
                    raise ValueError('目标必须是实际缓存文件，不能是待译文件')
                target_raw = path.read_bytes()
            base_raw = target_raw if target_raw is not None else b'{"version":1,"entries":[]}'
            new_raw = import_document(raw, incoming, base_raw, offline=path.name.lower() == 'offline.json')
            if not messagebox.askyesno('确认导入', '即将批量覆盖当前缓存的译文并创建备份。请确认游戏已退出，保存期间不要启动游戏。继续吗？'):
                return
            if digest(origin.read_bytes()) != digest(raw):
                raise ValueError('导出来源已变化，请重新导出')
            if target_raw is None:
                create_offline_cache(path, new_raw)
                status = '导入完成；新建离线缓存：' + str(path)
            else:
                backup = commit_cache(path, digest(target_raw), new_raw)
                status = '导入完成；备份：' + str(backup)
            self.refresh_cache(force=True, schedule=False)
            self.cache_status.set(status)
        except (OSError, ValueError, UnicodeError, subprocess.SubprocessError) as exc:
            messagebox.showerror('导入失败', str(exc))

    def save_translation(self):
        selected = self.tree.selection()
        if not selected:
            messagebox.showerror('无法保存', '请先选择一条缓存'); return
        try:
            index = int(selected[0]); source, old = self.rows[index]
            value = self.translation_text.get('1.0', 'end-1c')
            path = Path(self.cache_dir.get()) / self.cache_file.get()
            validate_translation(source, value, OFFLINE_TRANSLATION_UNITS if path.name.lower() == 'offline.json' else 1000)
            ensure_game_closed()
            if not self.cache_signature or str(path.resolve()) != self.cache_signature[0]:
                raise ValueError('缓存路径已更改，请先刷新')
            raw = path.read_bytes()
            if digest(raw) != self.cache_hash:
                raise ValueError('缓存文件已发生变化；未覆盖，请先复制编辑内容再刷新')
            data = json.loads(raw.decode('utf-8-sig'))
            if data['entries'][index]['source'] != source or data['entries'][index]['translation'] != old:
                raise ValueError('缓存条目不一致；未覆盖')
            data['entries'][index]['translation'] = value
            new_raw = json.dumps(data, ensure_ascii=False, indent=2).encode('utf-8')
            backup = commit_cache(path, self.cache_hash, new_raw)
            self.refresh_cache(force=True, schedule=False)
            self.cache_status.set('译文已保存；首次备份：' + str(backup))
        except (OSError, ValueError, UnicodeError, subprocess.SubprocessError, KeyError, IndexError) as exc:
            messagebox.showerror('保存失败', str(exc))


if __name__ == '__main__':
    App().mainloop()

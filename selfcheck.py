#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""轻和浏览器 v5 · 交付前自查

检查项：
  1. 设置页写入的每个 key 都在外壳白名单内，且确实是 AppSettings 的可写属性
  2. 页面发出的每个桥接消息类型 / action 都被外壳处理
  3. v5 已删除的设置项没有任何残留引用
  4. 外壳设计常量与 CSS 间距/圆角全部是 4 的整数倍
  5. 页面用到的 QH.* API 在 bridge.js 中都存在
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.abspath(__file__))
# 交付包里源码在「源码/」，工程里在「src/QingheBrowser/」，两种布局都要能跑。
_candidates = [os.path.join(ROOT, "src", "QingheBrowser"), os.path.join(ROOT, "源码")]
SRC = next((p for p in _candidates if os.path.isdir(p)), _candidates[0])
WEB = os.path.join(SRC, "web")

problems = []
notes = []


def read(path):
    with open(path, "r", encoding="utf-8") as f:
        return f.read()


def strip_comments(text, is_css=False):
    """Remove /* */ and // comments so documentation mentions do not count as references."""
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    if not is_css:
        text = re.sub(r"(?m)^\s*//.*$", "", text)
        text = re.sub(r"(?<![:'\"/])//[^\n]*", "", text)
    return text


def all_files(ext, base):
    out = []
    for dirpath, _dirs, names in os.walk(base):
        if os.sep + "obj" in dirpath or os.sep + "bin" in dirpath:
            continue
        for n in names:
            if n.endswith(ext):
                out.append(os.path.join(dirpath, n))
    return out


cs_files = all_files(".cs", SRC)
web_files = all_files(".html", WEB) + all_files(".js", WEB)

# ---------------------------------------------------------------- 1. settings keys
bridge_cs = read(os.path.join(SRC, "Shell", "MainForm.Bridge.cs"))
models_cs = read(os.path.join(SRC, "Core", "Models.cs"))
settings_html = read(os.path.join(WEB, "settings.html"))
welcome_html = read(os.path.join(WEB, "welcome.html"))
about_html = read(os.path.join(WEB, "about.html"))

wl_match = re.search(r"AllowedSettingKeys\s*=\s*new[^\\{]*\{(.*?)\n    \};", bridge_cs, re.S)
whitelist = set(re.findall(r'"([A-Za-z][A-Za-z0-9]*)"', wl_match.group(1))) if wl_match else set()
if not whitelist:
    problems.append("无法解析外壳设置白名单 AllowedSettingKeys")

settings_props = set(re.findall(r"(?m)^\s*public\s+[A-Za-z_][\w<>,\.\[\]\?]*\s+(\w+)\s*\{\s*get;\s*set;", models_cs))
if not settings_props:
    problems.append("无法解析 AppSettings 的属性列表")
# 页面用 camelCase，模型用 PascalCase；外壳用 IgnoreCase 反射，所以这里同样忽略大小写。
settings_props = {p.lower() for p in settings_props}
whitelist = {k.lower() for k in whitelist}

page_keys = set(re.findall(r'data-key="([A-Za-z][A-Za-z0-9]*)"', settings_html))
for path in web_files:
    text = read(path)
    page_keys |= set(re.findall(r'k:\s*"([A-Za-z][A-Za-z0-9]*)"', text))
    page_keys |= set(re.findall(r'save\(\s*"([A-Za-z][A-Za-z0-9]*)"', text))
page_keys = {k.lower() for k in page_keys}

# 这些 key 只由外壳自身写入，页面不暴露是正确行为。
SHELL_ONLY_KEYS = {"firstrundone"}

for key in sorted(page_keys):
    if key not in whitelist:
        problems.append("设置页写入了白名单之外的 key: %s" % key)
    if key not in settings_props:
        problems.append("设置页写入了 AppSettings 中不存在的属性: %s" % key)

for key in sorted(whitelist - page_keys - SHELL_ONLY_KEYS):
    notes.append("白名单里有但设置页未暴露的 key: %s" % key)

# ---------------------------------------------------------------- 2. bridge messages
handled_types = set(re.findall(r'case\s+"([\w.]+)":', bridge_cs))
posted_types = set()
for path in web_files:
    text = read(path)
    posted_types |= set(re.findall(r'QH\.post\(\s*"([\w.]+)"', text))
    posted_types |= set(re.findall(r'post\(\s*"([\w.]+)"', text))

for t in sorted(posted_types):
    if t in ("ready", "state"):
        continue
    if t not in handled_types:
        problems.append("页面发出的消息类型外壳未处理: %s" % t)

action_block = re.search(
    r"private void HandleBridgeAction\(.*?\n    private ", bridge_cs, re.S)
handled_actions = set(re.findall(r'case\s+"(\w+)":', action_block.group(0))) if action_block else set()
if not handled_actions:
    problems.append("无法解析 HandleBridgeAction 的分支列表")
posted_actions = set()
for path in web_files:
    text = read(path)
    posted_actions |= set(re.findall(r'a:\s*"(\w+)"', text))

for a in sorted(posted_actions):
    if a not in handled_actions:
        problems.append("页面发出的 action 外壳未处理: %s" % a)

# ---------------------------------------------------------------- 3. removed settings
removed = [
    "themeId", "accentColor", "showMenuBar", "showStatusBar", "showTabBar",
    "showMemoryMeter", "compactTabs", "uiFontFamily", "ultraLowMemoryHint",
    "enableSpellCheck", "showRecentOnNewTab", "titleBarColor",
]
for name in removed:
    for path in cs_files + web_files:
        text = strip_comments(read(path), is_css=path.endswith(".css"))
        if re.search(r"\b%s\b" % re.escape(name), text):
            problems.append("已删除的设置项仍有引用: %s (%s)" % (name, os.path.relpath(path, SRC)))

# ---------------------------------------------------------------- 4. 4px grid
# 只有"像素尺寸"类常量才受 4px 栅格约束；计数、消息号、Win32 常量不是尺寸。
PIXEL_NAME = re.compile(r"(Height|Width|Pad|Gap|Size|Radius|Margin|Offset|Inset)$")
design_const = re.compile(r"private const int (\w+)\s*=\s*(\d+)\s*;")
for path in cs_files:
    if os.sep + "Shell" not in path:
        continue
    text = read(path)
    for name, value in design_const.findall(text):
        if not PIXEL_NAME.search(name):
            continue
        n = int(value)
        if n % 4 != 0:
            problems.append("外壳尺寸常量不是 4 的倍数: %s = %d (%s)" % (name, n, os.path.basename(path)))

css = read(os.path.join(WEB, "css", "app.css"))
css_props = ("padding", "margin", "gap", "border-radius", "height", "min-height",
             "width", "min-width", "max-width", "top", "left", "right", "bottom")
for prop in css_props:
    for m in re.finditer(r"(?<![\w-])%s(?:-[a-z]+)?\s*:\s*([^;{}]+);" % re.escape(prop), css):
        for px in re.findall(r"(-?\d+(?:\.\d+)?)px", m.group(1)):
            n = float(px)
            if n % 4 != 0:
                problems.append("CSS %s 出现非 4 倍数: %spx -> %s" % (prop, px, m.group(0).strip()[:80]))

# token 自身必须都是 4 的倍数
for name, value in re.findall(r"(--sp-\d+|--r-[a-z]+)\s*:\s*(\d+)px", css):
    if int(value) % 4 != 0 and name != "--r-full":
        problems.append("CSS 变量不是 4 的倍数: %s = %spx" % (name, value))

# ---------------------------------------------------------------- 5. QH API
bridge_js = read(os.path.join(WEB, "js", "bridge.js"))
exposed = set(re.findall(r"^\s{4}(\w+)\s*[:,]", bridge_js, re.M))
exposed |= set(re.findall(r"get (\w+)\(\)", bridge_js))
for path in web_files:
    text = read(path)
    for api in sorted(set(re.findall(r"QH\.(\w+)", text))):
        if api not in exposed:
            problems.append("页面使用了 bridge.js 未提供的 QH.%s (%s)" % (api, os.path.basename(path)))

# ---------------------------------------------------------------- report
print("=" * 68)
print("轻和浏览器 v5 · 交付前自查")
print("=" * 68)
print("外壳设置白名单: %d 项 | 设置页暴露: %d 项" % (len(whitelist), len(page_keys)))
print("外壳处理的消息类型: %d | 页面发出: %d" % (len(handled_types), len(posted_types)))
print("外壳处理的 action: %d | 页面发出: %d" % (len(handled_actions), len(posted_actions)))
print("-" * 68)
if notes:
    for n in notes:
        print("[提示] " + n)
    print("-" * 68)
if problems:
    print("发现 %d 个问题：" % len(problems))
    for p in problems:
        print("  ✗ " + p)
    sys.exit(1)
print("✓ 全部检查通过")

#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""CS 括号检查器：单遍词法扫描，正确处理注释/字符串/字符字面量/逐字字符串"""
import sys, os

def scan(path):
    s = open(path, encoding='utf-8-sig').read()
    stack = []
    pairs = {')': '(', ']': '[', '}': '{'}
    i, n = 0, len(s)
    line = 1
    errs = []
    while i < n:
        c = s[i]
        if c == '\n':
            line += 1; i += 1; continue
        # 行注释
        if c == '/' and i + 1 < n and s[i+1] == '/':
            j = s.find('\n', i)
            i = n if j < 0 else j
            continue
        # 块注释
        if c == '/' and i + 1 < n and s[i+1] == '*':
            j = s.find('*/', i + 2)
            if j < 0:
                errs.append('line %d: 块注释未闭合' % line)
                break
            line += s.count('\n', i, j)
            i = j + 2
            continue
        # 逐字字符串 @"..."
        if c == '@' and i + 1 < n and s[i+1] == '"':
            i += 2
            while i < n:
                if s[i] == '"':
                    if i + 1 < n and s[i+1] == '"':
                        i += 2; continue
                    i += 1; break
                if s[i] == '\n': line += 1
                i += 1
            continue
        # 普通字符串
        if c == '"':
            i += 1
            while i < n:
                if s[i] == '\\': i += 2; continue
                if s[i] == '"': i += 1; break
                if s[i] == '\n':
                    errs.append('line %d: 字符串跨行未闭合' % line)
                    line += 1
                i += 1
            continue
        # 字符字面量
        if c == "'":
            i += 1
            while i < n:
                if s[i] == '\\': i += 2; continue
                if s[i] == "'": i += 1; break
                i += 1
            continue
        if c in '([{':
            stack.append((c, line)); i += 1; continue
        if c in ')]}':
            if not stack:
                errs.append('line %d: 多余的 %s' % (line, c))
            else:
                top, tl = stack[-1]
                if top != pairs[c]:
                    errs.append('line %d: %s 与 line %d 的 %s 不匹配' % (line, c, tl, top))
                stack.pop()
            i += 1; continue
        i += 1
    for c, l in stack:
        errs.append('line %d: %s 未闭合' % (l, c))
    return errs

base = os.path.dirname(os.path.abspath(__file__))
targets = sys.argv[1:] or ['Common.cs', 'Extra.cs', 'Agent.cs', 'Tunnel.cs', 'Client.cs', 'Gui.cs', 'GuiMain.cs']
bad = 0
for f in targets:
    p = os.path.join(base, f)
    if not os.path.exists(p):
        print('%-12s [missing]' % f); continue
    e = scan(p)
    if e:
        bad += 1
        print('%-12s ✗ %d 处问题' % (f, len(e)))
        for x in e[:8]: print('    ' + x)
    else:
        print('%-12s ✓ 括号配平' % f)
print('\n结论：' + ('有问题，见上' if bad else '全部通过'))

# Makes IconData.g.cs: the GUI's icons as WPF path data, from the SVGs of Bootstrap Icons (devices) and Fluent UI
# System Icons (everything else), both MIT (LICENSE-*.txt here).
#   python make-icons.py <bootstrap-icons/icons folder> <@fluentui/svg-icons/icons folder>
# (npm packages bootstrap-icons 1.13.2 and @fluentui/svg-icons 1.1.348.) Arcticons is for devices neither has.
import re, sys, os
BS, FL = sys.argv[1], sys.argv[2]
ICONS = [
    # key, set, name
    ('Memory', 'bs', 'memory'), ('Cpu', 'bs', 'cpu'), ('Disk', 'bs', 'device-hdd'), ('Cd', 'bs', 'disc'),
    ('Floppy', 'bs', 'floppy'), ('Network', 'bs', 'ethernet'), ('Sound', 'bs', 'volume-up'), ('Mouse', 'bs', 'mouse2'),
    ('Game', 'bs', 'controller'), ('Monitor', 'bs', 'display'), ('Share', 'bs', 'folder-symlink'), ('Printer', 'bs', 'printer'),
    ('Computer', 'bs', 'pc-display-horizontal'),
    ('Speed', 'fl', 'top_speed_20_regular'), ('Play', 'fl', 'play_20_filled'), ('Pause', 'fl', 'pause_20_regular'),
    ('Power', 'fl', 'power_20_regular'), ('Stop', 'fl', 'stop_20_filled'), ('Settings', 'fl', 'settings_20_regular'),
    ('Warning', 'fl', 'warning_20_filled'), ('FullScreen', 'fl', 'full_screen_maximize_20_regular'),
    ('Check', 'fl', 'checkmark_20_regular'), ('Close', 'fl', 'dismiss_20_regular'), ('Standby', 'fl', 'weather_moon_20_regular'),
    ('Home', 'fl', 'home_20_regular'), ('FolderOpen', 'fl', 'folder_open_20_regular'), ('Document', 'fl', 'document_20_regular'),
    ('Snapshot', 'fl', 'camera_20_regular'), ('Snapshots', 'fl', 'history_20_regular'), ('Tools', 'fl', 'toolbox_20_regular'),
    ('Add', 'fl', 'add_20_regular'), ('Keyboard', 'fl', 'keyboard_20_regular'), ('Eject', 'fl', 'arrow_eject_20_regular'),
    ('Connect', 'fl', 'link_20_regular'), ('Disconnect', 'fl', 'link_dismiss_20_regular'), ('Info', 'fl', 'info_20_regular'),
    ('Dot', 'fl', 'circle_12_filled'),
]

NUM = re.compile(r'[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?')

def normalize(d):
    """SVG path data to WPF's mini-language: every number separated, arc flags (which SVG may write without
    separators, as in a1 1 0 011 1) split out."""
    out, i, cmd, argi = [], 0, None, 0
    counts = {'M': 2, 'L': 2, 'H': 1, 'V': 1, 'C': 6, 'S': 4, 'Q': 4, 'T': 2, 'A': 7, 'Z': 0}
    while i < len(d):
        c = d[i]
        if c.isspace() or c == ',': i += 1; continue
        if c.isalpha():
            cmd = c; argi = 0; out.append(c); i += 1; continue
        if cmd and cmd.upper() == 'A' and argi % 7 in (3, 4):
            out.append(c); i += 1; argi += 1; continue
        m = NUM.match(d, i)
        if not m: raise ValueError('bad path at %d: %r' % (i, d[i:i + 20]))
        out.append(m.group(0)); i = m.end(); argi += 1
    return ' '.join(out)

def shapes(svg):
    res = []
    for tag, attrs in re.findall(r'<(path|circle|rect|ellipse)\b([^>]*)/?>', svg):
        a = dict(re.findall(r'([\w-]+)="([^"]*)"', attrs))
        eo = a.get('fill-rule') == 'evenodd'
        if a.get('fill') == 'none': continue
        if tag == 'path': d = a['d']
        elif tag in ('circle', 'ellipse'):
            cx, cy = float(a.get('cx', 0)), float(a.get('cy', 0))
            rx = float(a.get('r', a.get('rx', 0))); ry = float(a.get('r', a.get('ry', 0)))
            d = f'M{cx - rx} {cy}a{rx} {ry} 0 1 0 {2 * rx} 0a{rx} {ry} 0 1 0 {-2 * rx} 0z'
        else:
            x, y, w, h = (float(a.get(k, 0)) for k in ('x', 'y', 'width', 'height'))
            d = f'M{x} {y}h{w}v{h}h{-w}z'
        res.append((normalize(d), eo))
    return res

lines = ['// Made by make-icons.py: do not edit. Bootstrap Icons and Fluent UI System Icons, MIT (LICENSE-*.txt).',
         'namespace Virarth.Gui;', '', 'static partial class Icons', '{',
         '    static readonly Dictionary<string, (double Size, (string Data, bool EvenOdd)[] Paths)> Data = new()', '    {']
for key, s, name in ICONS:
    svg = open(os.path.join(BS if s == 'bs' else FL, name + '.svg'), encoding='utf-8').read()
    vb = re.search(r'viewBox="([^"]+)"', svg).group(1).split()
    paths = ', '.join('(@"%s", %s)' % (p, 'true' if eo else 'false') for p, eo in shapes(svg))
    lines.append(f'        ["{key}"] = ({float(vb[2])}, [{paths}]),   // {s}: {name}')
lines += ['    };', '}', '']
open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'IconData.g.cs'), 'w', encoding='utf-8', newline='\n').write('\n'.join(lines))
print(len(ICONS), 'icons')

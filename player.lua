-- The interface of the player, drawn over the video. All sizes are for a screen 1080 units high.
-- The gamepad presses the same keys as the keyboard: see WinPub's ControlPlayer.
local mp = require 'mp'

local ACCENT, WHITE, MUTED, DARK, PANEL = '4CB878', 'FFFFFF', 'B4BCC6', '101215', '171B20'
local FONT, BOLD = 'Segoe UI', 'Segoe UI Semibold'
local MARGIN, SHOW_TIME = 80, 3.5
local has_pad = mp.get_opt('winpub-pad') == 'yes'
local subtitle = mp.get_opt('winpub-subtitle') or ''
local info, plot = mp.get_opt('winpub-info') or '', mp.get_opt('winpub-plot') or ''

local overlay = mp.create_osd_overlay('ass-events')
local ruler = mp.create_osd_overlay('ass-events')
ruler.compute_bounds, ruler.hidden = true, true

local W, H = 1920, 1080
local screen = 1080         -- real height in pixels
local p = {}               -- mpv properties
local out, zones = {}, {}  -- what is drawn, and what can be clicked
local panel = {shown = 0, till = 0}
local volume = {shown = 0, till = 0}
local note = {shown = 0, till = 0, label = '', value = ''}
local flash = {shown = 0, till = 0}
local menu                 -- {kind, title, items, index}
local menu_shown = 0
local target               -- where a running seek goes
local mouse = {x = -1, y = -1}
local started = false
local render

-- ---- drawing ----

local function color(rgb) return rgb:sub(5, 6) .. rgb:sub(3, 4) .. rgb:sub(1, 2) end

local function style(x, y, align, rgb, opacity, more)
    return string.format('{\\an%d\\pos(%.1f,%.1f)\\bord0\\shad0\\q2\\1c&H%s&\\1a&H%02X&%s}',
        align, x, y, color(rgb), math.floor(255 * (1 - math.max(0, math.min(1, opacity))) + 0.5), more or '')
end

local function shape(x, y, path, rgb, opacity, more)
    out[#out + 1] = style(x, y, 7, rgb, opacity, (more or '') .. '\\p1') .. path .. '{\\p0}'
end

local function box(x, y, w, h, r, rgb, opacity, more)
    if w <= 0 then return end
    r = math.min(r, w / 2, h / 2)
    local k = r * 0.4477
    shape(x, y, string.format(
        'm %.1f 0 l %.1f 0 b %.1f 0 %.1f %.1f %.1f %.1f l %.1f %.1f b %.1f %.1f %.1f %.1f %.1f %.1f l %.1f %.1f b %.1f %.1f 0 %.1f 0 %.1f l 0 %.1f b 0 %.1f %.1f 0 %.1f 0',
        r, w - r, w - k, w, k, w, r, w, h - r, w, h - k, w - k, h, w - r, h, r, h, k, h, h - k, h - r, r, k, k, r), rgb, opacity, more)
end

local function escape(text)
    return (text:gsub('\\', '\\\226\129\160'):gsub('{', '\\{'):gsub('[\r\n]+', ' '))
end

local function text(x, y, align, size, value, rgb, opacity, font)
    out[#out + 1] = style(x, y, align, rgb, opacity, string.format('\\fn%s\\fs%d', font or FONT, size)) .. escape(value)
end

local widths = {}
local function width(value, size, font)
    local key = (font or FONT) .. size .. value
    if not widths[key] then
        ruler.res_x, ruler.res_y = W, H
        ruler.data = string.format('{\\an7\\pos(0,0)\\bord0\\shad0\\q2\\fn%s\\fs%d}', font or FONT, size) .. escape(value)
        local r = ruler:update()
        local _, letters = value:gsub('[^\128-\191]', '')
        if not (r and r.x1 and r.x1 > 0) then return letters * size * 0.5 end
        widths[key] = r.x1
    end
    return widths[key]
end

local function fit(value, size, font, limit)
    if width(value, size, font) <= limit then return value end
    while #value > 0 and width(value .. '…', size, font) > limit do value = value:gsub('[^\128-\191][\128-\191]*$', '') end
    return value:gsub('%s+$', '') .. '…'
end

local function icon(name, x, y, s, rgb, opacity)
    if name == 'pause' then
        box(x - s * 0.36, y - s * 0.45, s * 0.26, s * 0.9, s * 0.07, rgb, opacity)
        box(x + s * 0.10, y - s * 0.45, s * 0.26, s * 0.9, s * 0.07, rgb, opacity)
    elseif name == 'play' then
        shape(x, y, string.format('m %.1f %.1f l %.1f 0 l %.1f %.1f', -s * 0.32, -s * 0.48, s * 0.5, -s * 0.32, s * 0.48), rgb, opacity)
    elseif name == 'check' then
        shape(x, y, string.format('m %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f',
            -s * 0.46, s * 0.02, -s * 0.32, -s * 0.12, -s * 0.12, s * 0.10, s * 0.32, -s * 0.36, s * 0.46, -s * 0.22, -s * 0.12, s * 0.38), rgb, opacity)
    elseif name == 'sound' then
        shape(x, y, string.format('m %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f l %.1f %.1f',
            -s * 0.45, -s * 0.16, -s * 0.2, -s * 0.16, s * 0.1, -s * 0.42, s * 0.1, s * 0.42, -s * 0.2, s * 0.16, -s * 0.45, s * 0.16), rgb, opacity)
        box(x + s * 0.24, y - s * 0.2, s * 0.1, s * 0.4, s * 0.05, rgb, opacity)
        box(x + s * 0.42, y - s * 0.32, s * 0.1, s * 0.64, s * 0.05, rgb, opacity)
    end
end

local function zone(x, y, w, h, action) zones[#zones + 1] = {x = x, y = y, w = w, h = h, action = action} end
local function inside(z) return mouse.x >= z.x and mouse.x <= z.x + z.w and mouse.y >= z.y and mouse.y <= z.y + z.h end

-- ---- words ----

local function clock(seconds)
    seconds = math.max(0, math.floor(seconds + 0.5))
    local h, m, s = math.floor(seconds / 3600), math.floor(seconds / 60) % 60, seconds % 60
    return h > 0 and string.format('%d:%02d:%02d', h, m, s) or string.format('%d:%02d', m, s)
end

local LANGUAGES = {rus = 'Русский', ru = 'Русский', eng = 'Английский', en = 'Английский', ukr = 'Украинский', uk = 'Украинский',
    fre = 'Французский', fra = 'Французский', ger = 'Немецкий', deu = 'Немецкий', spa = 'Испанский', ita = 'Итальянский',
    jpn = 'Японский', kor = 'Корейский', chi = 'Китайский', zho = 'Китайский', pol = 'Польский', tur = 'Турецкий'}

local function track_name(track)
    local title = track.title or ''
    return LANGUAGES[title:lower()] or (title ~= '' and title) or LANGUAGES[(track.lang or ''):lower()] or track.lang or ('Дорожка ' .. track.id)
end

local CODECS = {eac3 = 'Dolby Digital+', ac3 = 'Dolby Digital', truehd = 'Dolby TrueHD', dts = 'DTS', aac = 'AAC'}
local function track_details(track)
    if track.type ~= 'audio' then return '' end
    local n = track['demux-channel-count']
    local channels = n and (({[1] = 'моно', [2] = 'стерео', [6] = '5.1', [8] = '7.1'})[n] or n .. ' кан.')
    local parts = {}
    if CODECS[track.codec or ''] then parts[1] = CODECS[track.codec] end
    if channels then parts[#parts + 1] = channels end
    return table.concat(parts, ' · ')
end

local function tracks(kind)
    local result = {}
    for _, t in ipairs(p['track-list'] or {}) do if t.type == kind then result[#result + 1] = t end end
    return result
end

-- ---- what the keys do ----

local function show(what, seconds)
    what.till = mp.get_time() + (seconds or SHOW_TIME)
    render()
end

local function pause()
    mp.commandv('no-osd', 'cycle', 'pause')
    show(flash, 0.5)
    show(panel)
end

local function seek_to(time)
    if not p.duration then return end
    target = math.max(0, math.min(p.duration - 1, time))
    mp.commandv('no-osd', 'seek', target, 'absolute')
    show(panel)
end

local function seek(step) seek_to((target or p['time-pos'] or 0) + step) end

local function change_volume(step)
    mp.commandv('no-osd', 'add', 'volume', step)
    show(volume, 1.5)
end

local function skip(step) mp.commandv('script-message', 'winpub-skip', tostring(step)) end

local menu_keys
local function close_menu()
    if not menu then return end
    menu = nil
    for _, k in ipairs(menu_keys) do mp.remove_key_binding('menu-' .. k[1]) end
    mp.set_property_native('user-data/winpub/menu', false)
    render()
end

local function choose()
    local item = menu.items[menu.index]
    mp.set_property(menu.kind == 'audio' and 'aid' or 'sid', item.id)
    close_menu()
    show(panel)
end

local function move(step)
    menu.index = (menu.index - 1 + step) % #menu.items + 1
    render()
end

menu_keys = {
    {'UP', function() move(-1) end}, {'DOWN', function() move(1) end}, {'ENTER', choose}, {'SPACE', choose},
    {'ESC', close_menu}, {'BS', close_menu}, {'LEFT', close_menu}, {'RIGHT', function() end},
}

local function open_menu(kind)
    close_menu()
    local items, index = {}, 1
    if kind == 'sub' then items[1] = {id = 'no', name = 'Выключены', details = '', active = true} end
    for _, t in ipairs(tracks(kind)) do
        items[#items + 1] = {id = tostring(t.id), name = track_name(t), details = track_details(t), active = t.selected}
        if t.selected then
            index = #items
            if kind == 'sub' then items[1].active = false end
        end
    end
    if #items == 0 then return end
    menu = {kind = kind, title = kind == 'audio' and 'Озвучка' or 'Субтитры', items = items, index = index}
    for _, k in ipairs(menu_keys) do mp.add_forced_key_binding(k[1], 'menu-' .. k[1], k[2], {repeatable = k[1] == 'UP' or k[1] == 'DOWN'}) end
    mp.set_property_native('user-data/winpub/menu', true)
    render()
end

-- The next track; for subtitles "off" comes after the last one.
local function next_track(kind)
    local all, now = tracks(kind), 0
    if #all == 0 then return end
    for i, t in ipairs(all) do if t.selected then now = i end end
    local chosen = all[now + 1] or kind == 'audio' and all[1] or nil
    mp.set_property(kind == 'audio' and 'aid' or 'sid', chosen and tostring(chosen.id) or 'no')
    note.label = kind == 'audio' and 'Озвучка' or 'Субтитры'
    note.value = chosen and track_name(chosen) or 'выключены'
    show(note, 2)
end

-- A short press takes the next track, a long one opens the list.
local function track_key(kind)
    local timer
    return function(key)
        if key.event == 'down' then
            if timer then timer:kill() end
            timer = mp.add_timeout(0.4, function()
                timer = nil
                open_menu(kind)
            end)
        elseif key.event == 'press' or key.event == 'up' and timer then
            if timer then timer:kill() end
            timer = nil
            if menu then close_menu() else next_track(kind) end
        end
    end
end

-- ---- parts of the picture ----

-- Strips that meet exactly on whole pixels: a gap or an overlap would show as a line.
local function scrim(opacity, height)
    local steps, pixel = 90, H / screen
    local function edge(i) return math.floor((H - height + height * i / steps) / pixel + 0.5) * pixel end
    for i = 1, steps do box(0, edge(i - 1), W, edge(i) - edge(i - 1), 0, '000000', opacity * 0.9 * (i / steps) ^ 1.25) end
end

local function wrap(value, size, limit, lines)
    local result, line = {}, ''
    for word in value:gmatch('%S+') do
        local longer = line == '' and word or line .. ' ' .. word
        if line ~= '' and width(longer, size) > limit then
            if #result == lines - 1 then
                result[lines] = fit(longer .. ' …', size, FONT, limit)
                return result
            end
            result[#result + 1], line = line, word
        else
            line = longer
        end
    end
    if line ~= '' then result[#result + 1] = line end
    return result
end

-- What a paused film shows on top of the position: what it is and what it is about.
local function draw_about(o, bottom)
    local lines = wrap(plot, 30, math.min(1240, W - 2 * MARGIN), 4)
    for i, line in ipairs(lines) do text(MARGIN, bottom - (#lines - i) * 42, 4, 30, line, WHITE, o * 0.86) end
    local y = bottom - #lines * 42 - (#lines > 0 and 12 or 0)
    local gamma = (p['video-params'] or {}).gamma
    local facts = info .. ((gamma == 'pq' or gamma == 'hlg') and ' · HDR' or '')
    if facts ~= '' then
        text(MARGIN, y, 4, 30, fit(facts, 30, FONT, W - 2 * MARGIN), MUTED, o)
        y = y - 52
    end
    return y
end

local function draw_panel(o)
    scrim(o, p.pause and 760 or 420)
    local time, duration = target or p['time-pos'] or 0, p.duration or 0
    local bottom = H - 176
    if p.pause then bottom = draw_about(o, bottom) end
    if subtitle ~= '' then
        text(MARGIN, bottom, 4, 36, fit(subtitle, 36, FONT, W - 2 * MARGIN), p.pause and WHITE or MUTED, o)
        bottom = bottom - 60
    end
    text(MARGIN, bottom, 4, 60, fit(p['media-title'] or '', 60, BOLD, W - 2 * MARGIN), WHITE, o, BOLD)

    local y = H - 104
    icon(p.pause and 'play' or 'pause', MARGIN + 16, y, 36, WHITE, o)
    zone(MARGIN - 14, y - 30, 60, 60, pause)
    local left, right = clock(time), '−' .. clock(duration - time)
    local side = duration >= 3600 and 122 or 92
    text(MARGIN + 60, y, 4, 32, left, WHITE, o, BOLD)
    text(W - MARGIN, y, 6, 32, right, MUTED, o)
    local x0 = MARGIN + 60 + side + 16
    local w = W - MARGIN - side - 40 - x0
    local area = {x = x0 - 6, y = y - 28, w = w + 12, h = 56}
    local hover = inside(area)
    local h = hover and 14 or 10
    box(x0, y - h / 2, w, h, h / 2, WHITE, o * 0.22)
    if duration > 0 then
        local done = math.max(0, math.min(1, time / duration))
        local cached = math.min(1, (p['demuxer-cache-time'] or 0) / duration)
        if cached > done then box(x0, y - h / 2, w * cached, h, h / 2, WHITE, o * 0.28) end
        box(x0, y - h / 2, math.max(h, w * done), h, h / 2, ACCENT, o)
        box(x0 + w * done - 14, y - 14, 28, 28, 14, WHITE, o)
        if hover then
            local at = math.max(0, math.min(1, (mouse.x - x0) / w))
            local label = clock(at * duration)
            local lw = width(label, 28, BOLD) + 32
            box(x0 + at * w - lw / 2, y - 76, lw, 44, 12, PANEL, o * 0.95)
            text(x0 + at * w, y - 54, 5, 28, label, WHITE, o, BOLD)
        end
        zone(area.x, area.y, area.w, area.h, function() seek_to((mouse.x - x0) / w * duration) end)
    end

    if duration > 0 then text(W - MARGIN, H - 52, 6, 26, 'закончится в ' .. os.date('%H:%M', os.time() + math.floor(duration - time)), MUTED, o) end
end

local last_menu
local function draw_menu(o)
    local m = menu or last_menu
    if not m then return end
    last_menu = m
    local w, row, shown = 640, 84, 9
    local x, y = W - w - 40 + (1 - o) * 60, 40
    box(0, 0, W, H, 0, '000000', o * 0.35)
    box(x, y, w, H - 80, 32, PANEL, o * 0.96)
    text(x + 44, y + 68, 4, 46, m.title, WHITE, o, BOLD)
    local first = math.max(0, math.min(m.index - math.ceil(shown / 2), #m.items - shown))
    for i = first + 1, math.min(#m.items, first + shown) do
        local item, top = m.items[i], y + 130 + (i - first - 1) * (row + 6)
        local on = i == m.index
        if on then box(x + 20, top, w - 40, row, 18, WHITE, o) end
        if item.active then icon('check', x + 60, top + row / 2, 30, on and '2E8F57' or ACCENT, o) end
        local dw = item.details ~= '' and width(item.details, 26) + 24 or 0
        text(x + 96, top + row / 2, 4, 32, fit(item.name, 32, BOLD, w - 150 - dw), on and DARK or WHITE, o, BOLD)
        if dw > 0 then text(x + w - 44, top + row / 2, 6, 26, item.details, on and '4A525C' or MUTED, o) end
        if menu then
            zone(x + 20, top, w - 40, row, function()
                menu.index = i
                choose()
            end)
            zones[#zones].item = i
        end
    end
    local keys = has_pad and 'A  выбрать      B  закрыть' or 'Enter  выбрать      Esc  закрыть'
    text(x + 44, H - 84, 4, 26, keys, MUTED, o)
end

local function draw_volume(o)
    local w, x, y = 420, W - 420 - MARGIN, 64
    box(x, y, w, 76, 38, PANEL, o * 0.92)
    icon('sound', x + 48, y + 38, 38, WHITE, o)
    box(x + 88, y + 34, 230, 8, 4, WHITE, o * 0.22)
    box(x + 88, y + 34, 230 * math.min(1, (p.volume or 0) / 100), 8, 4, ACCENT, o)
    text(x + w - 34, y + 38, 6, 30, string.format('%d', p.volume or 0), WHITE, o, BOLD)
end

local function draw_note(o)
    local label, value = note.label, fit(note.value, 32, BOLD, 760)
    local lw = width(label, 28)
    local w = lw + 16 + width(value, 32, BOLD) + 72
    local x, y = (W - w) / 2, 64
    box(x, y, w, 76, 38, PANEL, o * 0.92)
    text(x + 36, y + 38, 4, 28, label, MUTED, o)
    text(x + 52 + lw, y + 38, 4, 32, value, WHITE, o, BOLD)
end

local function draw_waiting()
    local phase = math.floor(mp.get_time() * 12)
    for i = 0, 11 do
        local a = i * math.pi / 6
        box(W / 2 + 44 * math.sin(a) - 6, H / 2 - 44 * math.cos(a) - 6, 12, 12, 6, WHITE, 0.12 + 0.88 * ((i - phase) % 12) / 11)
    end
    if not started then
        text(W / 2, H / 2 + 110, 5, 42, fit(p['media-title'] or '', 42, BOLD, W - 400), WHITE, 1, BOLD)
        text(W / 2, H / 2 + 160, 5, 30, subtitle, MUTED, 1)
    end
end

local animation = mp.add_periodic_timer(1 / 30, function() render() end)
animation:kill()
local second = mp.add_periodic_timer(1, function() render() end)
second:kill()

local previous = mp.get_time()
render = function()
    local size = mp.get_property_native('osd-dimensions')
    if not size or size.h == 0 then return end
    W, screen = H * size.w / size.h, size.h
    out, zones = {}, {}
    local now = mp.get_time()
    local step = math.min(now - previous, 0.05) / 0.16
    previous = now

    local moving = false
    local function fade(value, on)
        local goal = on and 1 or 0
        if value ~= goal then
            value = goal > value and math.min(1, value + step) or math.max(0, value - step)
            moving = moving or value ~= goal
        end
        return value
    end
    panel.shown = fade(panel.shown, started and not menu and (p.pause or now < panel.till))
    volume.shown = fade(volume.shown, now < volume.till)
    flash.shown = fade(flash.shown, now < flash.till)
    note.shown = fade(note.shown, now < note.till)
    menu_shown = fade(menu_shown, menu ~= nil)

    local waiting = not started or p['paused-for-cache'] or p.seeking
    if panel.shown > 0 then draw_panel(panel.shown) end
    if waiting then draw_waiting()
    elseif flash.shown > 0 then
        box(W / 2 - 75, H / 2 - 75, 150, 150, 75, DARK, flash.shown * 0.6)
        icon(p.pause and 'pause' or 'play', W / 2, H / 2, 66, WHITE, flash.shown)
    end
    if volume.shown > 0 then draw_volume(volume.shown) end
    if note.shown > 0 then draw_note(note.shown) end
    if menu_shown > 0 then draw_menu(menu_shown) end

    overlay.res_x, overlay.res_y = W, H
    overlay.data = table.concat(out, '\n')
    overlay:update()
    if moving or waiting then animation:resume() else animation:kill() end
    if panel.shown > 0 or volume.shown > 0 or note.shown > 0 or flash.shown > 0 then second:resume() else second:kill() end
end

-- ---- events ----

for name, kind in pairs({pause = 'bool', duration = 'number', volume = 'number', ['time-pos'] = 'number', ['media-title'] = 'string',
    ['track-list'] = 'native', ['video-params'] = 'native', ['paused-for-cache'] = 'bool', seeking = 'bool', ['demuxer-cache-time'] = 'number'}) do
    mp.observe_property(name, kind, function(_, value)
        p[name] = value
        -- These change all the time; the timer above is enough for them.
        if name ~= 'time-pos' and name ~= 'demuxer-cache-time' then render() end
    end)
end
mp.observe_property('osd-dimensions', 'native', function()
    widths = {}
    render()
end)
mp.register_event('playback-restart', function()
    target = nil
    if not started then
        started = true
        show(panel)
    end
    render()
end)

mp.observe_property('mouse-pos', 'native', function(_, pos)
    local size = mp.get_property_native('osd-dimensions')
    if not pos or not size or size.h == 0 then return end
    local x, y = pos.x * H / size.h, pos.y * H / size.h
    local first = mouse.x == -1
    if x == mouse.x and y == mouse.y then return end
    mouse.x, mouse.y = x, y
    if first or not pos.hover then return end
    if menu then
        for _, z in ipairs(zones) do
            if z.item and inside(z) then menu.index = z.item end
        end
        render()
    else
        show(panel)
    end
end)

local function click()
    for i = #zones, 1, -1 do
        if inside(zones[i]) then return zones[i].action() end
    end
    if menu then close_menu() else pause() end
end

for _, k in ipairs({
    {'ENTER', pause}, {'SPACE', pause}, {'MBTN_LEFT', click}, {'MBTN_LEFT_DBL', function() end},
    {'LEFT', function() seek(-10) end, true}, {'RIGHT', function() seek(10) end, true},
    {'Shift+LEFT', function() seek(-60) end, true}, {'Shift+RIGHT', function() seek(60) end, true},
    {'UP', function() change_volume(5) end, true}, {'DOWN', function() change_volume(-5) end, true},
    {'WHEEL_UP', function() change_volume(5) end}, {'WHEEL_DOWN', function() change_volume(-5) end},
    {'TAB', function() show(panel) end}, {'PGUP', function() skip(-1) end}, {'PGDWN', function() skip(1) end},
    {'f', function() mp.commandv('cycle', 'fullscreen') end}, {'ESC', function() mp.commandv('quit') end}, {'BS', function() mp.commandv('quit') end},
}) do mp.add_forced_key_binding(k[1], 'key-' .. k[1], k[2], {repeatable = k[3] or false}) end
for key, kind in pairs({a = 'audio', ['ф'] = 'audio', s = 'sub', ['ы'] = 'sub'}) do
    mp.add_forced_key_binding(key, 'key-' .. key, track_key(kind), {complex = true})
end

-- ---- the refresh rate of the screen ----

if mp.get_opt('winpub-rate') == 'yes' then
    -- Runs when the file is open and the window is not: the app sets the screen up and answers.
    mp.add_hook('on_preloaded', 50, function(hook)
        local fps
        for _, t in ipairs(mp.get_property_native('track-list') or {}) do
            if t.type == 'video' and not t.image and t['demux-fps'] then fps = fps or t['demux-fps'] end
        end
        if not fps then return end
        hook:defer()
        local done = false
        local function continue()
            if done then return end
            done = true
            hook:cont()
        end
        mp.register_script_message('winpub-ready', continue)
        mp.add_timeout(6, continue)
        mp.commandv('script-message', 'winpub-rate', tostring(fps))
    end)
end

-- ---- what the video card adds ----

local upscale, generate = mp.get_opt('winpub-upscale'), mp.get_opt('winpub-generate') == 'yes'
if upscale or generate then
    local applied
    mp.observe_property('video-dec-params', 'native', function(_, video)
        if not video or not video.w or applied == mp.get_property('path') then return end
        applied = mp.get_property('path')
        if upscale then
            local width, height = mp.get_property_number('display-width'), mp.get_property_number('display-height')
            local scale = width and height and math.min(width / video.w, height / video.h) or 1
            local hdr = video.gamma == 'pq' or video.gamma == 'hlg'
            if scale > 1.05 and video.w <= 1920 and not hdr then
                mp.commandv('vf', 'add', string.format('@upscale:d3d11vpp=scaling-mode=%s:scale=%.4f', upscale, scale))
            end
        end
        if generate then mp.commandv('vf', 'add', '@generate:amf_frc') end
    end)
end

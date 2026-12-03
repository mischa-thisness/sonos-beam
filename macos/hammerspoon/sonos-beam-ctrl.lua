-- Optional Hammerspoon alternative to Beam.app's built-in volume keys and Auto-Mute on Sleep.
-- Self-contained: load it with `dofile(...)` from ~/.hammerspoon/init.lua. While Beam.app is running the
-- app handles the volume keys and sleep/wake itself, and this script stands aside.
-- Requires BetterDisplay audio key interception disabled:
--   defaults write pro.betterdisplay.BetterDisplay audioMediaKeyDisabled -bool true
--   defaults write pro.betterdisplay.BetterDisplay audioKeyboardControl -bool false
--   defaults write pro.betterdisplay.BetterDisplay audioMediaControlNative -bool false

-- 10. Sonos Beam Rotary Knob, Native macOS Volume Keys & Sleep Guard
-- (Native macOS menu bar UI is handled by /Applications/Beam.app; Hammerspoon owns global media keys with zero extra TCC prompts)
local SONOS_BEAM_BIN = os.getenv("HOME") .. "/.local/bin/sonos-beam"

SonosBeamCtrl = {
  ip = "",
  room = "Beam",
  volume = nil,
  muted = false,
  captureVolumeKeys = true,
  pendingDelta = 0,
  flushTimer = nil,
  hudCanvas = nil,
  hudHideTimer = nil,
  mutedBySleep = false,
  screenLocked = false,
}

local function readJSONFile(path)
  local ok, data = pcall(hs.json.read, path)
  if ok and type(data) == "table" then return data end
  return {}
end

-- Beam.app (bundle id us.thisness.beam) has the same features built in; never handle a key or a sleep twice.
local function beamAppRunning()
  return hs.application.get("us.thisness.beam") ~= nil
end

local function loadSonosCfg()
  local cfg = readJSONFile(os.getenv("HOME") .. "/.config/sonos-beam/config.json")
  if cfg.beam_ip and cfg.beam_ip ~= "" then SonosBeamCtrl.ip = cfg.beam_ip end
  if cfg.beam_room and cfg.beam_room ~= "" then SonosBeamCtrl.room = cfg.beam_room end
  if cfg.capture_volume_keys ~= nil then
    SonosBeamCtrl.captureVolumeKeys = (cfg.capture_volume_keys ~= false)
  end
  return cfg
end

local function isBeamOutputActive()
  local curOut = hs.audiodevice.defaultOutputDevice()
  local name = curOut and curOut:name() or ""
  local low = name:lower()
  -- Built-in S/PDIF names from config/device-patterns.json, plus BlackHole (Secondary send).
  return (low:find("spdif", 1, true) ~= nil) or (low:find("s/pdif", 1, true) ~= nil)
    or (low:find("optical", 1, true) ~= nil) or (low:find("toslink", 1, true) ~= nil)
    or (low:find("blackhole", 1, true) ~= nil)
end

local function ipv4ToInt(text)
  local a, b, c, d = tostring(text or ""):match("^(%d+)%.(%d+)%.(%d+)%.(%d+)$")
  if not a then return nil end
  a, b, c, d = tonumber(a), tonumber(b), tonumber(c), tonumber(d)
  if a > 255 or b > 255 or c > 255 or d > 255 then return nil end
  return ((a * 256 + b) * 256 + c) * 256 + d
end

-- The interface whose own IPv4 subnet holds `ip` (most specific mask wins), or nil when the speaker
-- is only reachable through a router. Same rule as SonosDiscovery.onLinkInterface in Beam.app: a
-- speaker on a direct cable or a second port is reached there even when a VPN holds the default route.
local function onLinkInterface(ip)
  local target = ipv4ToInt(ip)
  if not target then return nil end
  local ok, names = pcall(hs.network.interfaces)
  if not ok or type(names) ~= "table" then return nil end
  local best, bestMask = nil, -1
  for _, name in ipairs(names) do
    local okD, details = pcall(hs.network.interfaceDetails, name)
    local v4 = okD and type(details) == "table" and details.IPv4 or nil
    if type(v4) == "table" and type(v4.Addresses) == "table" and type(v4.SubnetMasks) == "table" then
      for i, addr in ipairs(v4.Addresses) do
        local a, m = ipv4ToInt(addr), ipv4ToInt(v4.SubnetMasks[i])
        if a and m and m > 0 and m < 4294967295 and a ~= target
            and (a - a % (4294967296 - m)) == (target - target % (4294967296 - m)) and m > bestMask then
          best, bestMask = name, m
        end
      end
    end
  end
  return best
end

local function hideBeamHUD()
  if SonosBeamCtrl.hudHideTimer then
    SonosBeamCtrl.hudHideTimer:stop()
    SonosBeamCtrl.hudHideTimer = nil
  end
  if SonosBeamCtrl.hudCanvas then
    SonosBeamCtrl.hudCanvas:delete(0.18)
    SonosBeamCtrl.hudCanvas = nil
  end
end

local function showBeamVolumeHUD(vol, muted)
  if SonosBeamCtrl.hudHideTimer then
    SonosBeamCtrl.hudHideTimer:stop()
    SonosBeamCtrl.hudHideTimer = nil
  end
  local scr = hs.screen.primaryScreen():fullFrame()
  local w, h = 232, 68
  local x = scr.x + (scr.w - w) / 2
  local y = scr.y + scr.h - 148
  if not SonosBeamCtrl.hudCanvas then
    local c = hs.canvas.new({ x = x, y = y, w = w, h = h })
    c:level(hs.canvas.windowLevels.overlay)
    c:behavior({ "canJoinAllSpaces", "stationary", "ignoresCycle" })
    c[1] = {
      type = "rectangle",
      action = "strokeAndFill",
      roundedRectRadii = { xRadius = 16, yRadius = 16 },
      fillColor = { white = 0.08, alpha = 0.88 },
      strokeColor = { white = 1.0, alpha = 0.16 },
      strokeWidth = 1.0,
    }
    c[2] = {
      type = "text",
      text = "",
      textColor = { white = 0.96, alpha = 1.0 },
      textSize = 13.5,
      textAlignment = "left",
      frame = { x = 16, y = 12, w = w - 32, h = 20 },
    }
    c[3] = {
      type = "rectangle",
      action = "fill",
      roundedRectRadii = { xRadius = 4, yRadius = 4 },
      fillColor = { white = 1.0, alpha = 0.18 },
      frame = { x = 16, y = 44, w = w - 32, h = 8 },
    }
    c[4] = {
      type = "rectangle",
      action = "fill",
      roundedRectRadii = { xRadius = 4, yRadius = 4 },
      fillColor = { red = 0.35, green = 0.78, blue = 1.0, alpha = 0.98 },
      frame = { x = 16, y = 44, w = 0, h = 8 },
    }
    c:show(0.06)
    SonosBeamCtrl.hudCanvas = c
  end

  local v = math.max(0, math.min(100, math.floor((vol or 0) + 0.5)))
  local icon = muted and "🔇" or (v == 0 and "🔈" or (v < 45 and "🔉" or "🔊"))
  local label = muted and string.format("%s  %s  Muted", icon, SonosBeamCtrl.room) or string.format("%s  %s  %d%%", icon, SonosBeamCtrl.room, v)
  SonosBeamCtrl.hudCanvas[2].text = label
  SonosBeamCtrl.hudCanvas[4].frame = { x = 16, y = 44, w = (w - 32) * (muted and 0 or (v / 100.0)), h = 8 }
  SonosBeamCtrl.hudCanvas[4].fillColor = muted
    and { red = 1.0, green = 0.38, blue = 0.38, alpha = 0.9 }
    or  { red = 0.35, green = 0.78, blue = 1.0, alpha = 0.98 }

  SonosBeamCtrl.hudHideTimer = hs.timer.doAfter(1.15, hideBeamHUD)
end

local function beamSOAPAsync(path, service, action, bodyXml, onDone)
  loadSonosCfg()
  if not SonosBeamCtrl.ip or SonosBeamCtrl.ip == "" then
    if onDone then onDone(-1, "", "beam_ip not configured") end
    return
  end
  local payload = '<?xml version="1.0" encoding="utf-8"?>'
    .. '<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">'
    .. '<s:Body><u:' .. action .. ' xmlns:u="urn:schemas-upnp-org:service:' .. service .. ':1">'
    .. (bodyXml or "")
    .. '</u:' .. action .. '></s:Body></s:Envelope>'

  local args = {
    "-sS", "--max-time", "1.5",
    "-H", 'Content-Type: text/xml; charset="utf-8"',
    "-H", 'SOAPACTION: "urn:schemas-upnp-org:service:' .. service .. ':1#' .. action .. '"',
    "--data-binary", payload,
  }
  local iface = onLinkInterface(SonosBeamCtrl.ip)
  if iface then
    table.insert(args, 1, iface)
    table.insert(args, 1, "--interface")
  end
  table.insert(args, "http://" .. SonosBeamCtrl.ip .. ":1400" .. path)

  hs.task.new("/usr/bin/curl", function(code, out, err)
    if onDone then onDone(code, out or "", err or "") end
  end, args):start()
end

local function notifyBeamApp()
  hs.distributednotifications.post("us.thisness.beam.stateChanged")
end

local function syncBeamVolumeFromSpeaker(cb)
  beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetVolume",
    "<InstanceID>0</InstanceID><Channel>Master</Channel>",
    function(code, out)
      local v = tonumber(out:match("<CurrentVolume>(%d+)</CurrentVolume>") or "")
      if v then SonosBeamCtrl.volume = v end
      if cb then cb(v) end
    end)
end

local function flushPendingBeamDelta()
  SonosBeamCtrl.flushTimer = nil
  local delta = SonosBeamCtrl.pendingDelta
  if delta == 0 then return end
  SonosBeamCtrl.pendingDelta = 0

  -- Auto-unmute when turning volume up
  if delta > 0 and SonosBeamCtrl.muted then
    SonosBeamCtrl.muted = false
    beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
      "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>")
  end

  beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetRelativeVolume",
    string.format("<InstanceID>0</InstanceID><Channel>Master</Channel><Adjustment>%d</Adjustment>", delta),
    function(code, out)
      local nv = tonumber(out:match("<NewVolume>(%d+)</NewVolume>") or "")
      if nv then
        SonosBeamCtrl.volume = nv
        showBeamVolumeHUD(nv, SonosBeamCtrl.muted)
        notifyBeamApp()
      end
    end)
end

function sonosBeamVolume(delta)
  local d = tonumber(delta) or 0
  if d == 0 then return end
  SonosBeamCtrl.pendingDelta = SonosBeamCtrl.pendingDelta + d
  if SonosBeamCtrl.volume then
    SonosBeamCtrl.volume = math.max(0, math.min(100, SonosBeamCtrl.volume + d))
    if d > 0 then SonosBeamCtrl.muted = false end
    showBeamVolumeHUD(SonosBeamCtrl.volume, SonosBeamCtrl.muted)
  end
  if SonosBeamCtrl.flushTimer then
    SonosBeamCtrl.flushTimer:stop()
  end
  -- 20ms coalescing keeps single 1% knob/key clicks instant while smoothing fast spins
  SonosBeamCtrl.flushTimer = hs.timer.doAfter(0.020, flushPendingBeamDelta)
end

function sonosBeamMuteToggle()
  beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetMute",
    "<InstanceID>0</InstanceID><Channel>Master</Channel>",
    function(code, out)
      local cur = (out:match("<CurrentMute>(%d)</CurrentMute>") == "1")
      local desired = not cur
      SonosBeamCtrl.muted = desired
      beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
        string.format("<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>%d</DesiredMute>", desired and 1 or 0),
        function()
          showBeamVolumeHUD(SonosBeamCtrl.volume or 0, desired)
          notifyBeamApp()
        end)
    end)
end

function runSonosBeamCmd(args, hudPrefix, onDone)
  local t = hs.task.new(SONOS_BEAM_BIN, function(code, out, err)
    local text = ((out or "") .. "\n" .. (err or "")):gsub("^%s+", ""):gsub("%s+$", "")
    local firstLine = text:match("([^\r\n]+)") or (code == 0 and "Done" or "Failed")
    if hudPrefix then
      hs.alert.show(hudPrefix .. firstLine, 2.2)
    end
    notifyBeamApp()
    if onDone then onDone(code, text) end
  end, args)
  t:start()
end

function sonosBeamSwitchTV()
  runSonosBeamCmd({ "tv" }, "🔊 ", function() syncBeamVolumeFromSpeaker() end)
end

function sonosBeamToggle()
  runSonosBeamCmd({ "toggle" }, "", function() syncBeamVolumeFromSpeaker() end)
end

-- Intercept rotary volume knobs & native Mac Volume Up/Down/Mute keys when USB SPDIF Adapter (or BlackHole BeamLink) is active
-- Beam Gen 2 hardware amp floor is 1% integer resolution (GetVolumeDB/SetVolumeDB unsupported), so default step = 1% (⌥⇧ = 5% fast).
local function rearmBeamMediaTap()
  if SonosBeamCtrl.mediaTap then
    SonosBeamCtrl.mediaTap:stop()
    SonosBeamCtrl.mediaTap = nil
  end
  SonosBeamCtrl.mediaTap = hs.eventtap.new({ hs.eventtap.event.types.systemDefined }, function(e)
    local sys = e:systemKey()
    if not sys then return false end
    if not SonosBeamCtrl.captureVolumeKeys then return false end
    if not isBeamOutputActive() then return false end
    if sys.key ~= "SOUND_UP" and sys.key ~= "SOUND_DOWN" and sys.key ~= "MUTE" then
      return false
    end
    if beamAppRunning() then return false end
    if sys.down then
      local flags = e:getFlags()
      local fast = (flags.alt and flags.shift)
      local step = fast and 5 or 1
      if sys.key == "SOUND_UP" then
        sonosBeamVolume(step)
      elseif sys.key == "SOUND_DOWN" then
        sonosBeamVolume(-step)
      elseif sys.key == "MUTE" and not sys["repeat"] then
        sonosBeamMuteToggle()
      end
    end
    return true -- suppress macOS disabled "🚫" volume icon
  end):start()
end

loadSonosCfg()
rearmBeamMediaTap()

SonosBeamCtrl.cfgWatcher = hs.distributednotifications.new(function()
  loadSonosCfg()
end, "us.thisness.beam.configChanged"):start()

-- Keep Hammerspoon's volume tap at the head of the CGEventTap chain if BetterDisplay launches/restarts or displays reconfigure
SonosBeamCtrl.appWatcher = hs.application.watcher.new(function(appName, eventType)
  if eventType == hs.application.watcher.launched and appName == "BetterDisplay" then
    hs.timer.doAfter(2.0, rearmBeamMediaTap)
  end
end):start()

SonosBeamCtrl.screenWatcher = hs.screen.watcher.new(function()
  hs.timer.doAfter(2.5, rearmBeamMediaTap)
end):start()

-- Optional Auto-Mute on Mac Sleep / Screen Lock (toggled via Beam.app -> config.json auto_mute_on_sleep)
SonosBeamCtrl.sleepWatcher = hs.caffeinate.watcher.new(function(ev)
  if ev == hs.caffeinate.watcher.systemDidWake then
    hs.timer.doAfter(1.5, rearmBeamMediaTap)
  elseif ev == hs.caffeinate.watcher.screensDidLock then
    SonosBeamCtrl.screenLocked = true
  elseif ev == hs.caffeinate.watcher.screensDidUnlock then
    SonosBeamCtrl.screenLocked = false
  end
  local cfg = loadSonosCfg()
  if not cfg.auto_mute_on_sleep then return end
  if beamAppRunning() then
    SonosBeamCtrl.mutedBySleep = false
    return
  end
  if ev == hs.caffeinate.watcher.systemWillSleep or ev == hs.caffeinate.watcher.screensDidLock then
    if isBeamOutputActive() and not SonosBeamCtrl.muted then
      SonosBeamCtrl.mutedBySleep = true
      SonosBeamCtrl.muted = true
      beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
        "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>1</DesiredMute>", notifyBeamApp)
    end
  elseif ev == hs.caffeinate.watcher.systemDidWake or ev == hs.caffeinate.watcher.screensDidUnlock then
    -- Waking into the lock screen keeps the speaker muted until the user unlocks.
    if SonosBeamCtrl.mutedBySleep and not SonosBeamCtrl.screenLocked then
      SonosBeamCtrl.mutedBySleep = false
      SonosBeamCtrl.muted = false
      beamSOAPAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
        "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>", notifyBeamApp)
    end
  end
end):start()

syncBeamVolumeFromSpeaker()

-- Optional hotkeys: define a global `hyper` modifier table (e.g. {"cmd", "alt", "ctrl", "shift"}) in
-- init.lua before loading this script to enable them.
if type(hyper) == "table" then
  hs.hotkey.bind(hyper, "T", function() sonosBeamToggle() end)
  hs.hotkey.bind(hyper, "]", function() sonosBeamVolume(5) end)
  hs.hotkey.bind(hyper, "[", function() sonosBeamVolume(-5) end)
  hs.hotkey.bind(hyper, "\\", function() sonosBeamMuteToggle() end)
end

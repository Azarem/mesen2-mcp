-- description: TAS luck manipulation: records an RNG variable at every end of frame and reports how it advances (changes per frame, advances until a value repeats), and the frames where (value & mask) == target. Optionally pulses a button so lag frames shift the RNG like real input would.
-- includes: mesen_kit, tas_kit
-- frames: 600
-- args: addr (required), size (1|2|4, default 1), memType (default work RAM), mask (default full), target (value to find; omit to only analyse), maxMatches (default 100), sampleEvery (history rows to return, default 1, max 2000 rows), press ({button, from, period, hold, port}: optional input pulses)
if args.addr == nil then
  kit.finish({ error = "addr is required" })
  return
end

local rng = tas.rng({ addr = args.addr, size = args.size, mask = args.mask, memType = args.memType })
local lag = tas.lag()
local press = args.press
local pressStart = nil

if press then
  emu.addEventCallback(function()
    local frame = tas.frame()
    if frame >= (press.from or 0) then
      pressStart = pressStart or frame
      local hold = press.hold or 1
      local period = math.max(press.period or 2, hold)
      local input = {}
      input[press.button or "a"] = ((frame - pressStart) % period) < hold
      emu.setInput(input, press.port or 0)
    end
  end, emu.eventType.inputPolled)
end

local sampleEvery = math.max(args.sampleEvery or 1, 1)
local maxMatches = args.maxMatches or 100

emu.addEventCallback(function()
  local firstFrame = tas.frame() - #rng.history
  local rows = {}
  for i = 1, #rng.history, sampleEvery do
    if #rows >= 2000 then break end
    rows[#rows + 1] = { frame = firstFrame + i, value = rng.history[i] }
  end
  local advancesEveryFrame = #rng.changes >= #rng.history - 1
  local result = {
    frames = #rng.history,
    changes = #rng.changes,
    advancesEveryFrame = advancesEveryFrame,
    cycleAdvances = rng:cycle(),
    lagFrames = lag.count,
    lagFrameList = lag.frames,
    history = rows,
  }
  if args.target ~= nil then result.matches = rng:matches(args.target, maxMatches) end
  emu.mcp.result(result)
end, emu.eventType.endFrame)

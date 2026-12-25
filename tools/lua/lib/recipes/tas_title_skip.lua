-- description: TAS: find how early a title screen / intro accepts input. Presses a button (pulse) from a frame on and reports the first frame the game polls the pad, the lag frames, and the first frame a watched value reaches a target. Use fromReset=power so the boot is included.
-- includes: mesen_kit, tas_kit
-- frames: 1200
-- args: button (default "start"), port (default 0), from (first frame of the presses, default 0), hold (frames down, default 1), period (frames per press cycle, default 2), watch ({addr, size?, memType?, equals? | changes?}: stop when the value is reached), maxList (default 200)
local button = args.button or "start"
local port = args.port or 0
local from = args.from or 0
local hold = args.hold or 1
local period = math.max(args.period or 2, hold)
local maxList = args.maxList or 200
local watch = args.watch

local lag = tas.lag()
local started = nil
local reached = nil
local firstRead = nil
local initial = nil

local function readWatch()
  if not watch then return nil end
  local size = watch.size or 1
  if size == 1 then return kit.r8(watch.addr, watch.memType) end
  if size == 2 then return kit.r16(watch.addr, watch.memType) end
  return kit.r16(watch.addr, watch.memType) | (kit.r16(watch.addr + 2, watch.memType) << 16)
end

emu.addEventCallback(function()
  local frame = tas.frame()
  if frame >= from then
    started = started or frame
    local phase = (frame - started) % period
    local input = {}
    input[button] = phase < hold
    emu.setInput(input, port)
  end
end, emu.eventType.inputPolled)

emu.addEventCallback(function()
  local frame = tas.frame()
  if not firstRead and not emu.isLagFrame() then firstRead = frame end
  if watch and not reached then
    local v = readWatch()
    if initial == nil then initial = v end
    local hit
    if watch.equals ~= nil then hit = (v == watch.equals) else hit = (v ~= initial) end
    if hit then
      reached = { frame = frame, value = v }
      local lagFrames = {}
      for i = 1, math.min(#lag.frames, maxList) do lagFrames[i] = lag.frames[i] end
      kit.finish({
        reached = reached,
        firstInputReadFrame = firstRead,
        pressesStartedAt = started,
        lagFrames = lag.count,
        lagFrameList = lagFrames,
      })
    end
  end
end, emu.eventType.endFrame)

-- Without a watch (or when it is never reached) the host stops after the frame budget: publish the summary at every frame end.
emu.addEventCallback(function()
  if reached then return end
  local lagFrames = {}
  for i = 1, math.min(#lag.frames, maxList) do lagFrames[i] = lag.frames[i] end
  local readFrames = {}
  for i = 1, math.min(#lag.read, maxList) do readFrames[i] = lag.read[i] end
  emu.mcp.result({
    reached = false,
    firstInputReadFrame = firstRead,
    pressesStartedAt = started,
    lagFrames = lag.count,
    lagFrameList = lagFrames,
    readFrameList = readFrames,
  })
end, emu.eventType.endFrame)

-- description: TAS helpers for Mesen2 MCP scripts: exact per-poll input sequences, lag tracking, value series and RNG helpers.
-- requires: mesen_kit
--
-- Usage (via run_script includes=["tas_kit"]):
--   tas.frame()                      TAS movie frame (emu.getTasFrame()) while a TAS session drives the controllers, otherwise the end-of-frame events since the kit loaded
--   tas.play{ {frames=2, buttons={"start"}}, {frames=1}, ..., port=0, onDone=fn }
--                                    run-length input sequence applied at the controller polls that follow the call (row 0 = the next poll).
--                                    A segment may carry port= or ports={[0]={"a"},[1]={"b"}}. Returns a handle with :stop() and .row (rows applied).
--                                    Do not use it while a TAS session is active: the session already feeds the controllers.
--   tas.lag()                        tracker of lag frames: t.count, t.frames (the first 500 lag frame numbers), t.read (frames where the game read the input), t:stop()
--   tas.series(fn, every)            samples fn() at every end of frame: s.values[i] = {frame=, value=}; s:stop()
--   tas.rng{addr=, size=1|2|4, mask=, memType=}   watches an RNG variable: r:value(), r.history (value per frame), r.changes (frames it changed),
--                                    r:matches(target) (frames where value & mask == target), r:cycle() (number of advances until a value repeats, or nil)
--   tas.mask(buttons)                button mask of a list of names (a=1 b=2 x=4 y=8 l=16 r=32 up=64 down=128 left=256 right=512 select=1024 start=2048)
--   tas.buttons(mask)                list of button names of a mask
--   tas.movieInput(frame, port)      mask of a TAS movie row (emu.getTasInput), nil when no TAS session is active
tas = tas or {}

local maskOrder = { "a", "b", "x", "y", "l", "r", "up", "down", "left", "right", "select", "start" }

function tas.mask(buttons)
  local mask = 0
  for _, name in ipairs(buttons or {}) do
    for bit, n in ipairs(maskOrder) do
      if n == name then mask = mask | (1 << (bit - 1)) end
    end
  end
  return mask
end

function tas.buttons(mask)
  local list = {}
  for bit, n in ipairs(maskOrder) do
    if (mask & (1 << (bit - 1))) ~= 0 then list[#list + 1] = n end
  end
  return list
end

function tas.movieInput(frame, port)
  local m = emu.getTasInput(frame, port or 0)
  if m < 0 then return nil end
  return m
end

tas.frameCount = tas.frameCount or 0
local frameCounterRef = nil
local function ensureFrameCounter()
  if frameCounterRef then return end
  frameCounterRef = emu.addEventCallback(function() tas.frameCount = tas.frameCount + 1 end, emu.eventType.endFrame)
end
ensureFrameCounter()

function tas.frame()
  local f = emu.getTasFrame()
  if f >= 0 then return f end
  return tas.frameCount
end

-- Expands run-length segments into one {port -> button table} entry per poll row.
local function expand(sequence)
  local rows = {}
  local defaultPort = sequence.port or 0
  for _, seg in ipairs(sequence) do
    local frames = seg.frames or 1
    local perPort = {}
    if seg.ports then
      for port, buttons in pairs(seg.ports) do perPort[port] = buttons end
    else
      perPort[seg.port or defaultPort] = seg.buttons or {}
    end
    local inputs = {}
    for port, buttons in pairs(perPort) do
      local t = {}
      for _, name in ipairs(buttons) do t[name] = true end
      inputs[port] = t
    end
    for _ = 1, frames do rows[#rows + 1] = inputs end
  end
  return rows
end

function tas.play(sequence)
  local rows = expand(sequence)
  local handle = { row = 0, total = #rows }
  local start = emu.getPollCount()
  local ref
  ref = emu.addEventCallback(function()
    local row = emu.getPollCount() - start + 1
    if row < 1 then return end
    handle.row = row
    local inputs = rows[row]
    if inputs then
      for port, t in pairs(inputs) do emu.setInput(t, port) end
    elseif row == #rows + 1 then
      if sequence.onDone then sequence.onDone() end
    end
  end, emu.eventType.inputPolled)
  function handle:stop()
    if ref then emu.removeEventCallback(ref, emu.eventType.inputPolled) ref = nil end
  end
  return handle
end

function tas.lag()
  local t = { count = 0, frames = {}, read = {} }
  local ref = emu.addEventCallback(function()
    local frame = tas.frame()
    if emu.isLagFrame() then
      t.count = t.count + 1
      if #t.frames < 500 then t.frames[#t.frames + 1] = frame end
    elseif #t.read < 500 then
      t.read[#t.read + 1] = frame
    end
  end, emu.eventType.endFrame)
  function t:stop()
    if ref then emu.removeEventCallback(ref, emu.eventType.endFrame) ref = nil end
  end
  return t
end

function tas.series(fn, every)
  every = every or 1
  local s = { values = {} }
  local n = 0
  local ref = emu.addEventCallback(function()
    n = n + 1
    if n % every == 0 then s.values[#s.values + 1] = { frame = tas.frame(), value = fn() } end
  end, emu.eventType.endFrame)
  function s:stop()
    if ref then emu.removeEventCallback(ref, emu.eventType.endFrame) ref = nil end
  end
  return s
end

function tas.rng(def)
  local size = def.size or 1
  local mask = def.mask or ((1 << (8 * size)) - 1)
  local function read()
    local v
    if size == 1 then v = kit.r8(def.addr, def.memType)
    elseif size == 2 then v = kit.r16(def.addr, def.memType)
    else v = kit.r16(def.addr, def.memType) | (kit.r16(def.addr + 2, def.memType) << 16) end
    return v & mask
  end
  local r = { history = {}, changes = {} }
  local last = nil
  local ref = emu.addEventCallback(function()
    local v = read()
    local frame = tas.frame()
    r.history[#r.history + 1] = v
    if v ~= last then r.changes[#r.changes + 1] = frame end
    last = v
  end, emu.eventType.endFrame)
  function r:value() return read() end
  function r:matches(target, limit)
    local out = {}
    local first = tas.frame() - #self.history
    for i, v in ipairs(self.history) do
      if (v & mask) == (target & mask) then
        out[#out + 1] = first + i
        if limit and #out >= limit then break end
      end
    end
    return out
  end
  -- Number of RNG advances (value changes) until a value repeats, or nil when no value repeats in the history.
  function r:cycle()
    local seen = {}
    local last, step = nil, 0
    for _, v in ipairs(self.history) do
      if v ~= last then
        step = step + 1
        if seen[v] then return step - seen[v] end
        seen[v] = step
        last = v
      end
    end
    return nil
  end
  function r:stop()
    if ref then emu.removeEventCallback(ref, emu.eventType.endFrame) ref = nil end
  end
  return r
end

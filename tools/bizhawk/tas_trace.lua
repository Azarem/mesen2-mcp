-- BizHawk 2.x Lua: dump a per-frame trace of a playing movie, the ground truth for tools/tas_compare_bizhawk.py.
--
-- Usage (from the BizHawk folder; the movie plays from power-on while the script runs):
--   EmuHawk.exe --config=trace_config.json --movie="X.bk2" --lua="tas_trace.lua" ^
--               --userdata="out:C:/tmp/bizhawk_trace.csv;frames:100000" "Illusion of Gaia.smc"
-- userdata keys: out (CSV path, default bizhawk_trace.csv), frames (last frame to log, default 100000),
--                speed (speedmode percent, default 6399), exit (true: close BizHawk when done, default true),
--                wram (path: also write the initial 128 KB WRAM image there).
--
-- One CSV line per emulated frame, after that frame was emulated:
--   n,lag,lagcount,scene,x,y,nmi
--   n        frames emulated since the movie start (the same number as Mesen's TAS position F)
--   lag      1 when the game did not read the pad during that frame (BizHawk's lag flag)
--   lagcount BizHawk's cumulative lag counter
--   scene    Illusion of Gaia WRAM $0644 (word)   x,y   player position WRAM $09A2/$09A4 (words)
--   nmi      WRAM $0036 (word), the NMI counter the game increments in its NMI handler
-- The addresses are specific to Illusion of Gaia; edit PROBES for another game.

local function option(key, default)
  local v = userdata.get(key)
  if v == nil then return default end
  return v
end

local OUT = tostring(option("out", "bizhawk_trace.csv"))
local LAST = tonumber(option("frames", 100000))
local SPEED = tonumber(option("speed", 6399))
local EXIT = option("exit", true)
if EXIT == "false" then EXIT = false end

local PROBES = {
  { name = "scene", addr = 0x0644 },
  { name = "x", addr = 0x09A2 },
  { name = "y", addr = 0x09A4 },
  { name = "nmi", addr = 0x0036 },
}

local file = assert(io.open(OUT, "w"))
file:write("n,lag,lagcount")
for _, p in ipairs(PROBES) do file:write("," .. p.name) end
file:write("\n")

console.log("tas_trace: writing " .. OUT .. " for " .. LAST .. " frames; movie mode " .. tostring(movie.mode()))
if not movie.isloaded() then
  console.log("tas_trace: WARNING no movie is loaded; the trace will not match the movie.")
end
if emu.framecount() ~= 0 then
  console.log("tas_trace: WARNING the script started at frame " .. emu.framecount() .. " (start it at frame 0 of the movie).")
end
client.speedmode(SPEED)

-- Optional: dump the 128 KB of WRAM as it is when the script starts (the movie's power-on state, which is
-- randomized when the movie's sync settings say RandomizedInitialState).
local WRAM_DUMP = option("wram", nil)
if WRAM_DUMP ~= nil then
  local bytes = memory.read_bytes_as_array(0, 0x20000, "WRAM")
  local out = assert(io.open(tostring(WRAM_DUMP), "wb"))
  local chars = {}
  for i = 1, #bytes do chars[i] = string.char(bytes[i]) end
  out:write(table.concat(chars))
  out:close()
  console.log("tas_trace: wrote the initial WRAM (" .. #bytes .. " bytes) to " .. tostring(WRAM_DUMP))
end

local buffer = {}
local function flush()
  file:write(table.concat(buffer))
  file:flush()
  buffer = {}
end

local logged = 0
while logged < LAST do
  emu.frameadvance()
  local mode = movie.mode()
  if mode == "FINISHED" or mode == "INACTIVE" then
    console.log("tas_trace: the movie ended after " .. logged .. " frames (mode " .. mode .. ").")
    break
  end
  logged = logged + 1
  local parts = { tostring(emu.framecount()), emu.islagged() and "1" or "0", tostring(emu.lagcount()) }
  for _, p in ipairs(PROBES) do
    parts[#parts + 1] = tostring(memory.read_u16_le(p.addr, "WRAM"))
  end
  buffer[#buffer + 1] = table.concat(parts, ",") .. "\n"
  if #buffer >= 2000 then flush() end
  if logged % 20000 == 0 then console.log("tas_trace: " .. logged .. " frames") end
end

flush()
file:close()
console.log("tas_trace: done, " .. logged .. " frames written.")
client.speedmode(100)
if EXIT then client.exit() end

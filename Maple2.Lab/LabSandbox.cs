namespace Maple2.Lab;

// The Lua side of the sandbox. Runs once per state, after the base, string, table, math, coroutine and
// utf8 libraries are open and before the hook is set. It trims _G to the allowed names and replaces the
// library functions that could otherwise run unbounded inside one C call, where the instruction hook
// never fires:
//  - string.rep("", n) with an empty separator loops n times without allocating;
//  - table.insert/remove/move loop in C up to a length that __len may set to 2^63;
//  - pattern matching (find, match, gmatch, gsub) backtracks; each call's work is estimated first and
//    refused above PatternCostLimit;
//  - xpcall's handler and __gc finalizers run with hooks off, so xpcall is rebuilt on pcall and
//    metatables holding __gc are refused (__close is refused by the source scan in LabSource);
//  - a new coroutine starts its own hook count, so creating one is charged one hook period.
// Wrappers raise at level 2 or 3 so error positions point at the script line.
internal static class LabSandbox {
    public const string ChunkName = "=labhost";

    public const string Source = """
local fns, seed, patlimit = ...
local G = _G
local type, select, error, tostring, tonumber, rawget, next = type, select, error, tostring, tonumber, rawget, next
local setmetatable, pcall, collect = setmetatable, pcall, collectgarbage
local sfind, smatch, sgmatch, sgsub, srep, sformat, sbyte = string.find, string.match, string.gmatch, string.gsub, string.rep, string.format, string.byte
local tconcat, tpack, tunpack = table.concat, table.pack, table.unpack
local mtointeger, mtype, mult, MAXINT = math.tointeger, math.type, math.ult, math.maxinteger
local cocreate, cowrap = coroutine.create, coroutine.wrap
local charge, rawlog = fns.__charge, fns.__log
fns.__charge, fns.__log = nil, nil

local keep = {
  assert = true, error = true, getmetatable = true, ipairs = true, next = true, pairs = true, pcall = true,
  rawequal = true, rawget = true, rawlen = true, rawset = true, select = true, setmetatable = true,
  tonumber = true, tostring = true, type = true, xpcall = true, collectgarbage = true,
  _G = true, _VERSION = true, string = true, table = true, math = true, coroutine = true, utf8 = true,
}
local drop = {}
for k in next, G do
  if not keep[k] then drop[#drop + 1] = k end
end
for i = 1, #drop do G[drop[i]] = nil end

string.dump = nil
math.randomseed(seed)
math.randomseed = nil

G.setmetatable = function(t, mt)
  if type(mt) == "table" and rawget(mt, "__gc") ~= nil then
    error("setmetatable: __gc is not allowed", 2)
  end
  return setmetatable(t, mt)
end

G.collectgarbage = function(opt)
  if opt == nil or opt == "count" then return collect("count") end
  error("collectgarbage: only \"count\" is allowed", 2)
end

G.xpcall = function(f, handler, ...)
  local r = tpack(pcall(f, ...))
  if r[1] then return tunpack(r, 1, r.n) end
  return false, handler(r[2])
end

-- string.rep: an empty result for any count when the string and the separator are both empty.
string.rep = function(s, n, sep)
  if s == "" and (sep == nil or sep == "") then
    local k = tonumber(n)
    if k then return srep(s, k < 1 and k or 1, sep) end
  end
  return srep(s, n, sep)
end

-- Pattern cost: plain search is (n - m + 1) * m; a pattern with q quantifiers (*, +, -, ?, %b, %1-%9)
-- can backtrack C(n + q, q) ways from each of its starting points.
local function skipset(p, i, m)
  i = i + 1
  if sbyte(p, i) == 94 then i = i + 1 end
  repeat
    if i > m then return i end
    local c = sbyte(p, i)
    i = i + 1
    if c == 37 then i = i + 1 end
  until sbyte(p, i) == 93
  return i + 1
end

local function patcost(n, p, plain, anchorok)
  local m = #p
  if plain or not sfind(p, "[%^%$%*%+%-%?%.%(%)%[%]%%]") then
    if m == 0 then return n + 1 end
    local starts = n - m + 1
    if starts < 1 then return 1 end
    return starts * m
  end
  local i, q, anchored = 1, 0, false
  if anchorok and sbyte(p, 1) == 94 then anchored = true; i = 2 end
  while i <= m do
    local c = sbyte(p, i)
    local single = true
    if c == 37 then
      local d = sbyte(p, i + 1)
      if d == 98 then q = q + 1; i = i + 4; single = false
      elseif d == 102 then i = skipset(p, i + 2, m); single = false
      elseif d and d >= 49 and d <= 57 then q = q + 1; i = i + 2; single = false
      else i = i + 2 end
    elseif c == 91 then
      i = skipset(p, i, m)
    elseif c == 40 or c == 41 then
      i = i + 1; single = false
    else
      i = i + 1
    end
    if single then
      local e = sbyte(p, i)
      if e == 42 or e == 43 or e == 45 or e == 63 then q = q + 1; i = i + 1 end
    end
  end
  local starts = anchored and 1 or (n + 1)
  if q == 0 then return starts * m end
  local c = 1
  for k = 1, q do
    c = c * (n + k) / k
    if c > patlimit then return c end
  end
  return starts * c
end

local function checkpat(name, s, p, plain, anchorok)
  local ts, tp = type(s), type(p)
  if (ts == "string" or ts == "number") and (tp == "string" or tp == "number") then
    if patcost(#tostring(s), tostring(p), plain, anchorok) > patlimit then
      error("pattern too complex for this string in '" .. name .. "'", 3)
    end
  end
end

string.find = function(s, p, init, plain)
  checkpat("find", s, p, plain, true)
  return sfind(s, p, init, plain)
end
string.match = function(s, p, init)
  checkpat("match", s, p, false, true)
  return smatch(s, p, init)
end
string.gmatch = function(s, p, init)
  checkpat("gmatch", s, p, false, false)
  return sgmatch(s, p, init)
end
string.gsub = function(s, p, repl, n)
  checkpat("gsub", s, p, false, true)
  return sgsub(s, p, repl, n)
end

-- table.insert, table.remove and table.move with Lua 5.4 semantics, as Lua code so the hook counts them.
local function checkint(v, arg, name)
  local n = mtointeger(v)
  if n then return n end
  if type(v) == "number" then
    error(sformat("bad argument #%d to '%s' (number has no integer representation)", arg, name), 3)
  end
  error(sformat("bad argument #%d to '%s' (number expected, got %s)", arg, name, type(v)), 3)
end

local function checktab(t, arg, name)
  if type(t) ~= "table" then
    error(sformat("bad argument #%d to '%s' (table expected, got %s)", arg, name, type(t)), 3)
  end
end

local function getn(t)
  local n = #t
  if mtype(n) ~= "integer" then error("object length is not an integer", 3) end
  return n
end

table.insert = function(t, ...)
  checktab(t, 1, "insert")
  local e = getn(t) + 1
  local nargs = select("#", ...)
  if nargs == 1 then
    t[e] = (...)
    return
  elseif nargs == 2 then
    local pos, v = ...
    pos = checkint(pos, 2, "insert")
    if mult(e, pos - 1) or pos - 1 == e then
      error("bad argument #2 to 'insert' (position out of bounds)", 2)
    end
    for i = e, pos + 1, -1 do t[i] = t[i - 1] end
    t[pos] = v
    return
  end
  error("wrong number of arguments to 'insert'", 2)
end

table.remove = function(t, pos)
  checktab(t, 1, "remove")
  local size = getn(t)
  if pos == nil then pos = size else pos = checkint(pos, 2, "remove") end
  if pos ~= size and mult(size, pos - 1) then
    error("bad argument #2 to 'remove' (position out of bounds)", 2)
  end
  local v = t[pos]
  while pos < size do
    t[pos] = t[pos + 1]
    pos = pos + 1
  end
  t[pos] = nil
  return v
end

table.move = function(a1, f, e, t, a2)
  f = checkint(f, 2, "move")
  e = checkint(e, 3, "move")
  t = checkint(t, 4, "move")
  local dest = a1
  if a2 ~= nil then dest = a2 end
  checktab(a1, 1, "move")
  checktab(dest, a2 ~= nil and 5 or 1, "move")
  if e >= f then
    if not (f > 0 or e < MAXINT + f) then
      error("bad argument #3 to 'move' (too many elements to move)", 2)
    end
    local n = e - f + 1
    if t > MAXINT - n + 1 then
      error("bad argument #4 to 'move' (destination wrap around)", 2)
    end
    if t > e or t <= f or (a2 ~= nil and a1 ~= dest) then
      for i = 0, n - 1 do dest[t + i] = a1[f + i] end
    else
      for i = n - 1, 0, -1 do dest[t + i] = a1[f + i] end
    end
  end
  return dest
end

coroutine.create = function(f)
  charge()
  return cocreate(f)
end
coroutine.wrap = function(f)
  charge()
  return cowrap(f)
end

local function log(...)
  local args = tpack(...)
  local parts = {}
  for i = 1, args.n do parts[i] = tostring(args[i]) end
  local ok, r = rawlog(tconcat(parts, "\t"))
  if not ok then error(r, 2) end
end
G.log = log
G.print = log

local function wrap(raw)
  return function(...)
    local ok, r = raw(...)
    if ok then return r end
    error(r, 2)
  end
end
for name, raw in next, fns do G[name] = wrap(raw) end

-- Console helper (kept in the registry, not reachable from scripts): logs what an expression returns.
local function out(...)
  if select("#", ...) > 0 then log(...) end
end
return function(f)
  out(f())
end
""";
}

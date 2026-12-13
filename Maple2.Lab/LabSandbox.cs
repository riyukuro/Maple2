namespace Maple2.Lab;

// The Lua side of the sandbox. Runs once per state, after the base, string, table, math, coroutine and
// utf8 libraries are open and before the hook is set. It trims _G to the allowed names and replaces the
// library functions that could otherwise run unbounded inside one C call, where the instruction hook
// never fires:
//  - string.rep("", n) with an empty separator loops n times without allocating;
//  - table.insert/remove/move loop in C up to a length that __len may set to 2^63;
//  - pattern matching (find, match, gmatch, gsub) backtracks; each call's work is estimated from the
//    string length, the pattern length, its quantifiers and back-references, refused above
//    PatternCostLimit and charged below it;
//  - library calls whose C work grows with their input or output (rep, upper, lower, reverse, sub, byte,
//    char, format, pack, unpack, concat, sort, the utf8 functions, tonumber) are charged by size, about
//    one hook unit per 16 bytes or per element; the charge also checks the run's deadline;
//  - xpcall's handler and __gc finalizers run with hooks off, so xpcall is rebuilt on pcall and
//    metatables holding __gc are refused (__close is refused by the source scan in LabSource);
//  - a new coroutine starts its own hook count, so creating one is charged one hook period;
//  - the C coroutine.wrap and coroutine.close run pending __close values, and after a budget stop inside
//    a coroutine they would run them with that coroutine's hook off. wrap is rebuilt on resume and never
//    closes; close is refused once the run has stopped;
//  - tostring and format("%s") show tables, functions and threads by a per-state number, not by heap
//    address, and format("%p") is refused.
// Wrappers raise at level 2 or 3 so error positions point at the script line. This chunk is named "?",
// and pcall, xpcall, coroutine.resume, close and wrap drop a leading "?:<line>: ", so an error raised
// inside a wrapper reaches the script without a host position.
internal static class LabSandbox {
    public const string ChunkName = "=?";

    public const string Source = """
local fns, seed, patlimit, memcap = ...
local G = _G
local type, select, error, tostring, tonumber, rawget, next = type, select, error, tostring, tonumber, rawget, next
local setmetatable, pcall, collect = setmetatable, pcall, collectgarbage
local sfind, smatch, sgmatch, sformat, sbyte = string.find, string.match, string.gmatch, string.format, string.byte
local tconcat, tpack, tunpack = table.concat, table.pack, table.unpack
local mtointeger, mtype, mult, mlog, MAXINT = math.tointeger, math.type, math.ult, math.log, math.maxinteger
local cocreate, coresume, coclose = coroutine.create, coroutine.resume, coroutine.close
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

-- An error raised by this chunk's wrappers carries the position "?:<line>: " of host code. Every way a
-- script receives an error value (pcall, xpcall, resume, close, wrap) drops it; FormatError does the
-- same for the final message.
local function unhost(e)
  if type(e) == "string" then
    local rest = smatch(e, "^%?:%d+: (.*)$")
    if rest then return rest end
  end
  return e
end
local function cleaned(ok, ...)
  if ok then return ok, ... end
  return false, unhost((...))
end

G.pcall = function(...)
  return cleaned(pcall(...))
end

G.xpcall = function(f, handler, ...)
  local r = tpack(pcall(f, ...))
  if r[1] then return tunpack(r, 1, r.n) end
  return false, handler(unhost(r[2]))
end

-- Charges: units are hook units (one instruction each). charge returns false once the run has stopped
-- (by this charge or earlier), and the wrapper then raises.
local function charged(k)
  if not charge(k) then error("script stopped", 0) end
end
local function bytes(n)
  if n > 1024 then charged((n < memcap and n or memcap) // 16) end
end
local function count(k)
  if k > 64 then
    local c = memcap // 16
    charged(k < c and k or c)
  end
end
-- Pass-throughs that charge what a C call returned. Calls made through them are not tail calls, so a C
-- error names the library function.
local function counted(...)
  count(select("#", ...))
  return ...
end
local function sized(r)
  if type(r) == "string" then bytes(#r) end
  return r
end
local function size(v)
  local tv = type(v)
  if tv == "string" then return #v end
  if tv == "number" then return #tostring(v) end
  return 0
end
local function num(v)
  if type(v) == "number" then return v end
  if type(v) == "string" and #v < 64 then return tonumber(v) end
end

-- tostring: tables, functions, threads and userdata without __tostring show a per-state number in place
-- of their heap address.
local ids, lastid = setmetatable({}, {__mode = "k"}), 0
local function labtostring(...)
  local r = tostring(...)
  local v = ...
  local tv = type(v)
  if (tv == "table" or tv == "function" or tv == "thread" or tv == "userdata") and type(r) == "string" and #r < 256 then
    local prefix = smatch(r, "^(.-): 0x%x+$") or smatch(r, "^(.-): %(nil%)$")
    if prefix then
      local id = ids[v]
      if not id then
        lastid = lastid + 1
        id = lastid
        ids[v] = id
      end
      return prefix .. ": " .. id
    end
  end
  return r
end
G.tostring = labtostring

do
  local tonumber = tonumber
  G.tonumber = function(...)
    local e = ...
    if type(e) == "string" then bytes(#e) end
    return (tonumber(...))
  end
end

do
  local rep, upper, lower, reverse, sub, byte, char, format, pack, unpack, packsize =
    string.rep, string.upper, string.lower, string.reverse, string.sub, string.byte, string.char,
    string.format, string.pack, string.unpack, string.packsize

  -- string.rep: an empty result for any count when the string and the separator are both empty;
  -- otherwise charged by the result length before it is built.
  string.rep = function(s, n, sep)
    local k = num(n)
    if s == "" and (sep == nil or sep == "") then
      if k then return (rep(s, k < 1 and k or 1, sep)) end
    end
    if k and k > 1 then bytes((size(s) + size(sep)) * k) end
    return (rep(s, n, sep))
  end
  string.upper = function(...) bytes(size((...))) return (upper(...)) end
  string.lower = function(...) bytes(size((...))) return (lower(...)) end
  string.reverse = function(...) bytes(size((...))) return (reverse(...)) end
  string.sub = function(...) return sized(sub(...)) end
  string.byte = function(...) return counted(byte(...)) end
  string.char = function(...) count(select("#", ...)) return (char(...)) end
  string.pack = function(...) bytes(size((...))) return sized(pack(...)) end
  string.packsize = function(...) bytes(size((...))) return (packsize(...)) end
  string.unpack = function(...)
    local f, s = ...
    bytes(size(f) + size(s))
    return counted(unpack(...))
  end

  -- string.format: "%p" is refused and "%s" of a table, function, thread or userdata goes through
  -- tostring above.
  string.format = function(...)
    local fmt = ...
    local args = tpack(...)
    if type(fmt) == "string" then
      local i, a = 1, 1
      while true do
        local b, e, c = sfind(fmt, "%%[-+ #0-9.]*(.)", i)
        if not b then break end
        i = e + 1
        if c ~= "%" then
          a = a + 1
          if c == "p" then error("bad argument #" .. a .. " to 'format' ('%p' is not allowed)", 2) end
          if c == "s" then
            local tv = type(args[a])
            if tv == "table" or tv == "function" or tv == "thread" or tv == "userdata" then
              args[a] = labtostring(args[a])
            end
          end
        end
      end
    end
    return sized(format(tunpack(args, 1, args.n)))
  end
end

do
  local char, codepoint, len, offset = utf8.char, utf8.codepoint, utf8.len, utf8.offset
  utf8.char = function(...) count(select("#", ...)) return (char(...)) end
  utf8.codepoint = function(...) return counted(codepoint(...)) end
  utf8.len = function(...) bytes(size((...))) return counted(len(...)) end
  utf8.offset = function(...) bytes(size((...))) return counted(offset(...)) end
end

-- Pattern cost: plain search is (n - m + 1) * m. A pattern of length m is tried from each of its
-- n + 1 starting points (one when anchored); each try steps through up to m pattern items, q
-- quantifiers (*, +, -, ?, %b) can split the subject C(n + q, q) ways, and each back-reference
-- (%1-%9) compares up to n more characters.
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
  local i, q, br, anchored = 1, 0, 0, false
  if anchorok and sbyte(p, 1) == 94 then anchored = true; i = 2 end
  while i <= m do
    local c = sbyte(p, i)
    local single = true
    if c == 37 then
      local d = sbyte(p, i + 1)
      if d == 98 then q = q + 1; i = i + 4; single = false
      elseif d == 102 then i = skipset(p, i + 2, m); single = false
      elseif d and d >= 49 and d <= 57 then br = br + 1; i = i + 2; single = false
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
  local cost = (anchored and 1 or (n + 1)) * m
  for k = 1, q do
    cost = cost * (n + k) / k
    if cost > patlimit then return cost end
  end
  for _ = 1, br do
    cost = cost * (n + 1)
    if cost > patlimit then return cost end
  end
  return cost
end

local function checkpat(name, s, p, plain, anchorok)
  local ts, tp = type(s), type(p)
  if (ts == "string" or ts == "number") and (tp == "string" or tp == "number") then
    local cost = patcost(#tostring(s), tostring(p), plain, anchorok)
    if cost > patlimit then
      error("pattern too complex for this string in '" .. name .. "'", 3)
    end
    if cost >= 1024 then charged(cost // 16) end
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
do
  local gsub = string.gsub
  string.gsub = function(s, p, repl, n)
    checkpat("gsub", s, p, false, true)
    local r, k = gsub(s, p, repl, n)
    bytes(#r)
    return r, k
  end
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

-- table.concat, unpack, pack and sort: charged by element count (sort by n log n comparisons; a Lua
-- comparator is counted by the hook as well, and long strings are compared through a charged one).
do
  local concat, unpack, pack, sort = table.concat, table.unpack, table.pack, table.sort
  table.concat = function(...)
    local t, _, i, j = ...
    if type(t) == "table" then
      local first, last = num(i) or 1, num(j)
      if j == nil then last = #t end
      if type(first) == "number" and type(last) == "number" then count(last - first + 1) end
    end
    return sized(concat(...))
  end
  table.unpack = function(...) return counted(unpack(...)) end
  table.pack = function(...) count(select("#", ...)) return (pack(...)) end
  table.sort = function(...)
    local t = ...
    if type(t) == "table" then
      local n = #t
      if type(n) == "number" and n > 64 then count(n * mlog(n, 2)) end
    end
    -- The default order compares two strings in one C call each: when the table starts with a string
    -- and holds a long one, sort through a comparator that charges long compares by length. (A number
    -- first cannot meet a string without an error in the first partition.)
    if type(t) == "table" and (select("#", ...) < 2 or (select(2, ...)) == nil) and type(t[1]) == "string" then
      local n, long = #t, false
      for i = 1, n do
        local v = t[i]
        if type(v) == "string" and #v > 1024 then long = true break end
      end
      if long then
        sort(t, function(a, b)
          if type(a) == "string" and type(b) == "string" then
            local m = #a < #b and #a or #b
            if m > 1024 then charged(m // 16) end
          end
          return a < b
        end)
        return
      end
    end
    sort(...)
  end
end

-- coroutine.wrap on resume: an error comes back with the caller's position (as the C wrap does) and
-- the coroutine is left as it is, never closed.
do
  local create, resume, close = cocreate, coresume, coclose
  coroutine.create = function(f)
    charged()
    return (create(f))
  end
  coroutine.resume = function(...)
    return cleaned(resume(...))
  end
  coroutine.close = function(co)
    charged()
    return cleaned(counted(close(co)))
  end
end
coroutine.wrap = function(f)
  if type(f) ~= "function" then
    error("bad argument #1 to 'wrap' (function expected, got " .. type(f) .. ")", 2)
  end
  charged()
  local co = cocreate(f)
  return function(...)
    local r = tpack(coresume(co, ...))
    if r[1] then return tunpack(r, 2, r.n) end
    local e = unhost(r[2])
    if type(e) == "string" then error(e, 2) end
    error(e, 0)
  end
end

local function log(...)
  local args = tpack(...)
  local parts = {}
  for i = 1, args.n do parts[i] = labtostring(args[i]) end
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
-- Names starting with "__" are hidden host functions: they go, raw and without the prefix, to the prelude
-- (LabApi.Prelude), never to _G.
local hidden = {}
for name, raw in next, fns do
  if sbyte(name, 1) == 95 and sbyte(name, 2) == 95 then
    hidden[smatch(name, "^__(.*)$")] = raw
  else
    G[name] = wrap(raw)
  end
end

-- Console helper (kept in the registry, not reachable from scripts): logs what an expression returns.
local function out(...)
  if select("#", ...) > 0 then log(...) end
end
return function(f)
  out(f())
end, hidden
""";
}

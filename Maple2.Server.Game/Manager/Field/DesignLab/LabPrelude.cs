namespace Maple2.Server.Game.Manager.Field.DesignLab;

// The Lua side of the room's API v1 (DesignLabRoom registers the hidden host functions it calls). It runs once in each
// new state, before the script. A host error comes back as (false, message) and is raised at the script's line
// (error level 2); tables (lists, {x, y, z} targets) and functions (handlers, after/every) stay on this side, the host
// only sees numbers, strings and booleans. The returned function is the event function the room calls each tick.
internal static class LabPrelude {
    public const string Source = """
        local H = ...
        local error, type, rawget, tostring = error, type, rawget, tostring

        local function wrap(f)
          return function(...)
            local ok, r = f(...)
            if not ok then error(r, 2) end
            return r
          end
        end

        local function list(count, at)
          return function()
            local ok, n = count()
            if not ok then error(n, 2) end
            local t = {}
            for i = 1, n do
              local _, v = at(i)
              t[i] = v
            end
            return t
          end
        end

        cube = wrap(H.cube)
        fill = wrap(H.fill)
        uncube = wrap(H.uncube)
        uncube_at = wrap(H.uncube_at)
        uncube_all = wrap(H.uncube_all)
        cube_at = wrap(H.cube_at)

        spawn = wrap(H.spawn)
        despawn = wrap(H.despawn)
        alive = wrap(H.alive)
        talk = wrap(H.talk)
        npcs = list(H.npcs_count, H.npcs_at)
        local hp_cur, hp_max = H.hp, H.hpmax
        function hp(n)
          local ok, cur = hp_cur(n)
          if not ok then error(cur, 2) end
          if cur == nil then return nil end
          local _, max = hp_max(n)
          return cur, max
        end

        local host_portal = H.portal
        function portal(x, y, z, target, sec)
          local kind, tx, ty, tz = target, nil, nil, nil
          if type(target) == "table" then
            kind = "to"
            tx = rawget(target, 1) or rawget(target, "x")
            ty = rawget(target, 2) or rawget(target, "y")
            tz = rawget(target, 3) or rawget(target, "z")
          elseif type(target) ~= "string" then
            kind = nil
          end
          local ok, r = host_portal(x, y, z, kind, tx, ty, tz, sec)
          if not ok then error(r, 2) end
          return r
        end
        portal_on = wrap(H.portal_on)

        box = wrap(H.box)
        players_in = wrap(H.players_in)

        players = list(H.players_count, H.players_at)
        owner = wrap(H.owner)
        move = wrap(H.move)

        say = wrap(H.say)
        banner = wrap(H.banner)
        caption = wrap(H.caption)

        local handlers, calls = {}, {}
        local events = { npc_dead = true, enter = true, leave = true, timer = true, player_dead = true }

        timer = wrap(H.timer)
        local host_after, host_cancel = H.after, H.cancel
        local function later(every)
          return function(sec, fn)
            if type(fn) ~= "function" then error((every and "every" or "after") .. ": a function is needed", 2) end
            local ok, id = host_after(sec, every)
            if not ok then error(id, 2) end
            calls[id] = fn
            return id
          end
        end
        after = later(false)
        every = later(true)
        function cancel(id)
          local ok, r = host_cancel(id)
          if not ok then error(r, 2) end
          calls[id] = nil
          return r
        end
        now = wrap(H.now)

        function on(event, fn)
          if type(event) ~= "string" or not events[event] then
            error("on: unknown event " .. tostring(event) .. " (npc_dead, enter, leave, timer, player_dead)", 2)
          end
          if fn ~= nil and type(fn) ~= "function" then error("on: a function is needed", 2) end
          handlers[event] = fn
        end

        local host_finish = H.finish
        function finish(result, text)
          local ok, r = host_finish(result, text)
          if not ok then error(r, 2) end
          handlers, calls = {}, {}
        end

        return function(ev, a, b)
          if ev == "__call" then
            local f = calls[a]
            if b then calls[a] = nil end
            if f then return f() end
            return
          end
          local f = handlers[ev]
          if f then return f(a, b) end
        end
        """;
}

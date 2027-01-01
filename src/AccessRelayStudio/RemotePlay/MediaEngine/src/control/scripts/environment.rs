//! Trusted VM setup. User programs get the returned table only.
use mlua::{ChunkMode, Function, Lua, Result, Table};

pub(super) fn install(lua: &Lua, api: Table) -> Result<Table> {
    let bootstrap = lua
        .load(BOOTSTRAP)
        .set_mode(ChunkMode::Text)
        .eval::<Function>()?;
    bootstrap.call(api)
}

const BOOTSTRAP: &str = r##"-- Trusted host bootstrap. Only the returned environment is exposed to scripts.
local yield, check, pack = coroutine.yield, assert, table.pack
local floor, tointeger = math.floor, math.tointeger
local function int(v)
    return check(tointeger(v), "bit32 expects whole numbers")
end
local function word(n) return int(n) & 0xffffffff end
local function shift(x,n)
    if n >= 32 or n <= -32 then return 0 end
    return (word(x) << n) & 0xffffffff
end
local function rotate(x,n)
    n = int(n) % 32
    return shift(x,n) | shift(x,n-32)
end
local function field(f,w)
    f, w = int(f), int(w or 1)
    check(f >= 0 and w > 0 and f + w <= 32, "invalid bit field")
    return f, (1 << w) - 1
end
local function band(...)
    local args, x = pack(...), 0xffffffff
    for i=1,args.n do x = x & word(args[i]) end
    return x
end
local bit = {
    band = band,
    btest = function(...) return band(...) ~= 0 end,
    bor = function(...)
        local args, x = pack(...), 0
        for i=1,args.n do x = x | word(args[i]) end
        return x
    end,
    bxor = function(...)
        local args, x = pack(...), 0
        for i=1,args.n do x = x ~ word(args[i]) end
        return x
    end,
    bnot = function(x) return word(~word(x)) end,
    lshift = function(x,n) return shift(x,int(n)) end,
    rshift = function(x,n) return shift(x,-int(n)) end,
    arshift = function(x,n)
        n = int(n)
        if n <= 0 or word(x) < 0x80000000 then return shift(x,-n) end
        if n >= 32 then return 0xffffffff end
        return shift(x,-n) | shift(0xffffffff,32-n)
    end,
    lrotate = rotate,
    rrotate = function(x,n) return rotate(x,-int(n)) end,
    extract = function(x,f,w)
        local i,m = field(f,w)
        return shift(x,-i) & m
    end,
    replace = function(x,v,f,w)
        local i,m = field(f,w)
        return (word(x) & ~(m << i)) | ((word(v) & m) << i)
    end,
}
return function(api)
    local wait, until_at, replay = api.wait, api.wait_until, api.output.replay
    api.wait = function(n) wait(n) yield() end
    api.wait_until = function(n) if until_at(n) then yield() end end
    api.output.replay = function(ms,cols,data) replay(ms,cols,data) yield() end
    api.math = math
    api.math.atan2 = math.atan
    api.math.pow = function(a,b) return a ^ b end
    api.bit32 = bit
    api.ipairs, api.pairs, api.next = ipairs, pairs, next
    return api
end
"##;

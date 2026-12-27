// Tests of the real wasm_module.cpp against a fake simulator and a fake clock. See README.md.
#include <signal.h>
#include <sys/wait.h>
#include <unistd.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <functional>
#include <limits>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

// The sample buffers are private and the module has no way to ask for their size. The std headers are already
// included above, so this opens only the module's own classes.
#define private public
#include "wasm_module.cpp"
#undef private

namespace bridge_test
{
using usec = int64_t; // time since module_init, microseconds

constexpr usec k_ms    = 1000;
constexpr usec k_sec   = 1000 * k_ms;
constexpr usec k_never = std::numeric_limits<usec>::max();

double sec(const usec t) { return static_cast<double>(t) / k_sec; }

std::string format(const char* fmt, ...)
{
    char    text[2048];
    va_list args;
    va_start(args, fmt);
    (void)vsnprintf(text, sizeof(text), fmt, args);
    va_end(args);
    return text;
}

// ---------------------------------------------------------------- test data

// Every value is linear in its sample time, so each written number tells when it was sampled. Surfaces go out of
// their real range on purpose: they carry milliseconds.
struct field
{
    const char* name;
    double      base;
    double      rate; // per second
};

enum channel
{
    position,
    surfaces
};
constexpr channel k_channels[]      = {position, surfaces};
const char* const k_channel_names[] = {"position", "surfaces"};

const std::vector<field> k_fields[] = {{{"A:PLANE LATITUDE", 0.5, 1e-4},
                                        {"A:PLANE LONGITUDE", -1.2, 2e-4},
                                        {"A:PLANE ALTITUDE", 3000, 10},
                                        {"A:PLANE PITCH DEGREES", -2, 0.02},
                                        {"A:PLANE BANK DEGREES", 5, -0.05},
                                        {"A:PLANE HEADING DEGREES GYRO", 90, 0.5},
                                        {"A:PLANE HEADING DEGREES TRUE", 91, 0.5},
                                        {"A:VERTICAL SPEED", 10, 0.1},
                                        {"A:G FORCE", 1, 0.01},
                                        {"A:VELOCITY BODY Y", 1, 0.1},
                                        {"A:VELOCITY BODY Z", 200, 1},
                                        {"A:VELOCITY WORLD X", 100, 1},
                                        {"A:VELOCITY WORLD Z", -150, 1}},
                                       {{"A:AILERON POSITION", 0, 1000},
                                        {"A:ELEVATOR POSITION", 500, -1000},
                                        {"A:RUDDER POSITION", -500, 2000},
                                        {"K:AXIS_AILERONS_SET", 0, -1000},
                                        {"K:AXIS_ELEVATOR_SET", -500, 1000},
                                        {"K:AXIS_RUDDER_SET", 500, -2000}}};

double value_at(const field& f, const usec sampled) { return f.base + f.rate * sec(sampled); }

fsc::protocol::physics make_physics(const usec sampled)
{
    const auto&            f = k_fields[position];
    fsc::protocol::physics p{};
    p.lat            = value_at(f[0], sampled);
    p.lon            = value_at(f[1], sampled);
    p.alt_feet       = value_at(f[2], sampled);
    p.pitch          = value_at(f[3], sampled);
    p.bank           = value_at(f[4], sampled);
    p.hdg_deg_gyro   = value_at(f[5], sampled);
    p.hdg_deg_true   = value_at(f[6], sampled);
    p.vertical_speed = value_at(f[7], sampled);
    p.g_force        = value_at(f[8], sampled);
    p.v_body_y       = value_at(f[9], sampled);
    p.v_body_z       = value_at(f[10], sampled);
    p.vx             = value_at(f[11], sampled);
    p.vz             = value_at(f[12], sampled);
    return p;
}

fsc::protocol::surfaces make_surfaces(const usec sampled)
{
    const auto&             f = k_fields[surfaces];
    fsc::protocol::surfaces s{};
    s.ail_pos  = static_cast<int32_t>(std::lround(value_at(f[0], sampled)));
    s.elev_pos = static_cast<int32_t>(std::lround(value_at(f[1], sampled)));
    s.rud_pos  = static_cast<int32_t>(std::lround(value_at(f[2], sampled)));
    return s;
}

// ---------------------------------------------------------------- state of one run (each run has its own process)

// What the module wrote to one channel between the end of the previous frame and the end of this one.
struct written
{
    unsigned    mask = 0;                                        // which fields
    double      ts   = 0;                                        // sample time of the first field, seconds
    double      lo   = std::numeric_limits<double>::infinity();  // sample times over all fields
    double      hi   = -std::numeric_limits<double>::infinity();
    usec        last = -1; // time of the last write
    std::string text;      // numbers exactly as sent (trace only)

    // All fields are there, and all come from a sample time within `tolerance` seconds of `expected`.
    bool matches(const channel ch, const double expected, const double tolerance) const
    {
        const unsigned all = (1u << k_fields[ch].size()) - 1;
        return (mask & all) == all && std::fabs(lo - expected) <= tolerance && std::fabs(hi - expected) <= tolerance;
    }
};

struct frame_record
{
    usec    t = 0;
    written ch[2];
};

struct fake_sim
{
    freeze_state truth{};                        // the simulated aircraft
    freeze_state reported{};                     // last report sent to the module
    bool         any_report             = false; // the first report is always sent
    bool         hold_reports           = false; // reports are late: the module keeps a stale state
    bool         force_unfrozen_reports = false; // the reports say "not frozen" whatever the truth is
    bool         ignore_freeze          = false; // freeze commands have no effect

    std::vector<usec> releases; // times of the "0 (>K:FREEZE_*_SET)" commands
    int               unparsed = 0;

    bool frozen() const { return truth.lat_lon_freeze && truth.alt_freeze && truth.att_freeze; }
    bool unfrozen() const { return !truth.lat_lon_freeze && !truth.alt_freeze && !truth.att_freeze; }
    void set_frozen(const int value) { truth.lat_lon_freeze = truth.alt_freeze = truth.att_freeze = value; }
    // SIM DISABLED = 1. The simulator is assumed not to obey freeze commands meanwhile.
    void set_disabled(const bool value)
    {
        truth.sim_disabled = value;
        ignore_freeze      = value;
    }
};

// The desktop app: SimClient.cs sends control every 200 ms, Coordinator.cs relays physics and surfaces every 50 ms.
struct fake_app
{
    int  control      = 1;
    usec next_control = k_never;
    usec last_control = k_never;
    bool jitter       = false;
    usec delay        = 0;                  // network delay of the data
    usec next_data[2] = {k_never, k_never}; // sample time of the next packet; it arrives after `delay`, or up to 15 ms off with jitter
    usec first[2]     = {k_never, k_never}; // first sample since start_data
    usec last[2]      = {k_never, k_never}; // last sample sent
    int  sent[2]      = {0, 0};

    // Surfaces are sent 4 ms after physics.
    void start_data(const usec t)
    {
        for (const channel ch : k_channels)
            next_data[ch] = first[ch] = t + ch * 4 * k_ms;
    }
    void stop_data() { next_data[position] = next_data[surfaces] = k_never; }

    usec arrival(const channel ch) const
    {
        if (next_data[ch] == k_never)
            return k_never;
        return next_data[ch] + delay + (jitter ? ((sent[ch] * 7 + ch * 13) % 31 - 15) * k_ms : 0);
    }
};

usec                      now        = 0;
int64_t                   frame_no   = 0;
bool                      standalone = false; // which tick drives the frames
bool                      tracing    = false;
size_t                    max_samples[2];
fake_sim                  sim;
fake_app                  app;
frame_record              current;
std::vector<frame_record> frames;
FILE*                     report_pipe = nullptr;
std::string               run_label; // which stop time this run is about

// ---------------------------------------------------------------- calculator code

void apply_write(const std::string& name, const double value, const std::string& token)
{
    if (name == "L:FSC_CONTROL")
    {
        sim.truth.fsc_control = static_cast<int32_t>(value);
        return;
    }

    const std::pair<const char*, int32_t*> freezes[] = {{"K:FREEZE_LATITUDE_LONGITUDE_SET", &sim.truth.lat_lon_freeze},
                                                        {"K:FREEZE_ALTITUDE_SET", &sim.truth.alt_freeze},
                                                        {"K:FREEZE_ATTITUDE_SET", &sim.truth.att_freeze}};
    for (const auto& freeze : freezes)
    {
        if (name != freeze.first)
            continue;
        if (value == 0)
            sim.releases.push_back(now);
        if (!sim.ignore_freeze)
            *freeze.second = value != 0;
        return;
    }

    for (const channel ch : k_channels)
    {
        written& w = current.ch[ch];
        for (size_t i = 0; i < k_fields[ch].size(); ++i)
        {
            const field& f = k_fields[ch][i];
            if (name != f.name)
                continue;
            const double ts = (value - f.base) / f.rate;
            if (i == 0)
                w.ts = ts;
            w.mask |= 1u << i;
            w.lo   = std::min(w.lo, ts);
            w.hi   = std::max(w.hi, ts);
            w.last = now;
            if (tracing)
                w.text += " " + token;
            return;
        }
    }
}

// Understands "<number> (>NAME[, units])", repeated. Anything else is counted and reported as a failed check.
void run_calculator_code(const char* code)
{
    while (*code == ' ')
        ++code;
    while (*code)
    {
        char*        end   = nullptr;
        const double value = std::strtod(code, &end);
        const char*  open  = end + std::strspn(end, " ");
        const char*  close = std::strchr(open, ')');
        if (end == code || std::strncmp(open, "(>", 2) != 0 || !close)
        {
            ++sim.unparsed;
            return;
        }
        std::string name(open + 2, close);
        name = name.substr(0, name.find(','));
        apply_write(name, value, std::string(code, static_cast<size_t>(end - code)));
        code = close + 1 + std::strspn(close + 1, " ");
    }
}

// ---------------------------------------------------------------- driving the module

void set_now(const usec t)
{
    now                                  = t;
    std::chrono::steady_clock::current() = std::chrono::steady_clock::time_point(std::chrono::microseconds(1000 * k_sec + t));
}

template <typename T> void send(const DWORD kind, const DWORD request, const T& body)
{
    alignas(8) char raw[sizeof(SIMCONNECT_RECV_CLIENT_DATA) + sizeof(T)] = {};

    auto* msg        = reinterpret_cast<SIMCONNECT_RECV_CLIENT_DATA*>(raw);
    msg->dwID        = kind;
    msg->dwRequestID = request;
    std::memcpy(reinterpret_cast<char*>(&msg->dwData), &body, sizeof(T));
    fsc_fake_dispatch()(msg, sizeof(raw), nullptr);
}

void send_control(const int state)
{
    app.last_control = now;
    send(SIMCONNECT_RECV_ID_CLIENT_DATA, def_control, fsc::protocol::control{state});
}

template <typename T> void send_stamped(const DWORD request, T body, const usec sampled)
{
    body.session_id = 0x1234;
    body.time_ms    = static_cast<uint32_t>(sampled / k_ms + 5000000); // the sender has its own clock
    send(SIMCONNECT_RECV_ID_CLIENT_DATA, request, body);
}

void send_data(const channel ch, const usec sampled)
{
    if (ch == position)
        send_stamped(def_physics, make_physics(sampled), sampled);
    else
        send_stamped(def_surfaces, make_surfaces(sampled), sampled);
}

// Packets that were sampled just after the last regular one, but arrive only now.
void send_late_packets()
{
    static int count = 0;
    ++count;
    for (const channel ch : k_channels)
        send_data(ch, app.last[ch] + count * 10 * k_ms);
}

void frame()
{
    freeze_state report = sim.truth;
    if (sim.force_unfrozen_reports)
        report.lat_lon_freeze = report.alt_freeze = report.att_freeze = 0;
    if (!sim.hold_reports && (!sim.any_report || std::memcmp(&report, &sim.reported, sizeof(report)) != 0))
    {
        sim.reported   = report;
        sim.any_report = true;
        send(SIMCONNECT_RECV_ID_SIMOBJECT_DATA, def_state, report);
    }

    if (standalone)
        Update_StandAlone(1.0f / 60);
    else
        send(SIMCONNECT_RECV_ID_CLIENT_DATA, def_clock, 0);

    max_samples[position] = std::max(max_samples[position], phys_buf.buf_.size());
    max_samples[surfaces] = std::max(max_samples[surfaces], ctrl_buf.buf_.size());

    current.t = now;
    frames.push_back(current);
    current = {};
    ++frame_no;
}

// Plays messages and 60 fps frames in time order, up to but not including `until`.
void run(const usec until)
{
    for (;;)
    {
        const usec next_frame = frame_no * k_sec / 60;
        const usec t          = std::min({next_frame, app.next_control, app.arrival(position), app.arrival(surfaces)});
        if (t >= until)
            break;
        set_now(t);
        if (t == app.next_control)
        {
            app.next_control += 200 * k_ms;
            send_control(app.control);
            continue;
        }
        bool was_data = false;
        for (const channel ch : k_channels)
        {
            if (was_data || t != app.arrival(ch))
                continue;
            was_data     = true;
            app.last[ch] = app.next_data[ch];
            app.next_data[ch] += 50 * k_ms;
            ++app.sent[ch];
            send_data(ch, app.last[ch]);
        }
        if (!was_data)
            frame();
    }
    set_now(until);
}

// ---------------------------------------------------------------- checks (sent to the parent process)

void check(const std::string& what, const bool ok, const std::string& detail) { (void)fprintf(report_pipe, "%c\t%s\t%s%s\n", ok ? '+' : '-', what.c_str(), run_label.c_str(), detail.c_str()); }

std::string freeze_text() { return format("freeze lat_lon=%d alt=%d att=%d, FSC_CONTROL=%d", sim.truth.lat_lon_freeze, sim.truth.alt_freeze, sim.truth.att_freeze, sim.truth.fsc_control); }

void check_frozen() { check("aircraft ends frozen", sim.frozen(), freeze_text()); }
void check_unfrozen() { check("aircraft ends unfrozen", sim.unfrozen(), freeze_text()); }

// Guard: the scenario really starts from a slave that is frozen and follows the data.
void check_setup()
{
    const auto& f = frames.back();
    check("setup: slave is frozen and follows", sim.frozen() && f.ch[position].matches(position, sec(f.t) - 0.4, 0.05) && f.ch[surfaces].matches(surfaces, sec(f.t) - 0.4, 0.05), freeze_text());
}

void check_no_write(const char* when, const usec after)
{
    for (const channel ch : k_channels)
    {
        int  count = 0;
        usec last  = after;
        for (const auto& f : frames)
        {
            if (f.ch[ch].last <= after)
                continue;
            ++count;
            last = f.ch[ch].last;
        }
        check(format("no %s write %s", k_channel_names[ch], when), count == 0, format("%d frames with a write, the last one %.2f s after", count, sec(last - after)));
    }
}

// No value sampled before the data stream that was started last (blends of old and new are old too).
void check_no_old_value(const usec after)
{
    for (const channel ch : k_channels)
    {
        int    count  = 0;
        double oldest = std::numeric_limits<double>::infinity();
        for (const auto& f : frames)
        {
            if (f.ch[ch].last <= after || f.ch[ch].lo >= sec(app.first[ch]) - 0.001)
                continue;
            ++count;
            oldest = std::min(oldest, f.ch[ch].lo);
        }
        check(format("no old %s value after the release", k_channel_names[ch]), count == 0, format("%d frames, new data starts at %.3f s, oldest value written is from %.3f s", count, sec(app.first[ch]), oldest));
    }
}

// From 500 ms after the slave message, each frame writes the state of 0.4 s ago. The tolerance is wide because old packets
// also move the module's clock offset a little.
void check_followed(const usec slave)
{
    for (const channel ch : k_channels)
    {
        int total = 0, bad = 0;
        for (const auto& f : frames)
        {
            if (f.t < slave + 500 * k_ms)
                continue;
            ++total;
            bad += !f.ch[ch].matches(ch, sec(f.t) - 0.4, 0.2);
        }
        check(format("new %s data followed within 500 ms", k_channel_names[ch]), total > 0 && bad == 0, format("%d of %d frames without a value close to 0.4 s ago", bad, total));
    }
}

void check_final_values()
{
    for (const channel ch : k_channels)
    {
        const double expected = sec(app.last[ch]);
        const auto   last     = std::find_if(frames.rbegin(), frames.rend(), [=](const frame_record& f) { return f.ch[ch].mask != 0; });
        check(format("final %s value is the last received", k_channel_names[ch]), last != frames.rend() && last->ch[ch].matches(ch, expected, 0.0005),
              last == frames.rend() ? std::string("no write") : format("last received is from %.3f s, last written is from %.3f s", expected, last->ch[ch].ts));
    }
}

void check_buffers(const int limit = 20)
{
    for (const channel ch : k_channels)
    {
        const int samples = static_cast<int>(max_samples[ch]);
        check(format("%s buffer has at most %d samples", k_channel_names[ch], limit), samples <= limit, format("%d samples", samples));
    }
}

// ---------------------------------------------------------------- scenarios, k is the variant (stop time)

// The app connects as master, then becomes slave. Physics starts before the first control=2, as in the app.
void begin(const int k, const bool slave = true)
{
    app.next_control = (103 + k * 3 % 17) * k_ms; // never on a frame, so "more than 1 s" has no ties
    run(210 * k_ms);
    if (!slave)
        return;
    app.control = 2;
    app.start_data((215 + k * 5 % 17) * k_ms);
}

// Slave with data until 5.00 s + k * 17 ms. `just_before` is called 30 ms earlier. Returns the stop time.
usec slave_until_stop(const int k, void (*just_before)() = nullptr)
{
    const usec stop = 5 * k_sec + k * 17 * k_ms;
    run_label       = format("stop at %.3f s: ", sec(stop));
    begin(k);
    run(stop - 30 * k_ms);
    if (just_before)
        just_before();
    run(stop);
    check_setup();
    return stop;
}

// Stops the control messages. Returns the moment when they have been silent for 1 s.
usec stop_control()
{
    app.next_control = k_never;
    return app.last_control + k_sec;
}

// Stops the data and switches the app to master. Returns the time of the first control=1.
usec switch_to_master()
{
    app.stop_data();
    app.control = 1;
    return app.next_control;
}

void become_slave(const usec at)
{
    app.control      = 2;
    app.next_control = at;
}

void silence_checks(const usec limit)
{
    run(limit + 60 * k_sec);
    check_no_write("after 1 s of silence", limit);
    const auto sent = std::count_if(sim.releases.begin(), sim.releases.end(), [=](const usec t) { return t > limit && t <= limit + 100 * k_ms; });
    check("freeze release is sent", sent >= 3, format("%d release commands in the first 100 ms", static_cast<int>(sent)));
    const auto late = std::count_if(sim.releases.begin(), sim.releases.end(), [=](const usec t) { return t > limit + k_sec; });
    check("freeze release stops once it is reported", late == 0, format("%d release commands later than 1 s after the limit", static_cast<int>(late)));
    check("aircraft ends unfrozen with FSC_CONTROL 0", sim.unfrozen() && sim.truth.fsc_control == 0, freeze_text());
}

void app_silent(const int k)
{
    slave_until_stop(k);
    app.stop_data();
    silence_checks(stop_control());
}

void app_silent_late_packets(const int k)
{
    const usec stop  = slave_until_stop(k);
    const usec limit = stop_control();
    run(stop + 3 * k_sec);
    app.stop_data();
    run(stop + 10 * k_sec);
    send_late_packets();
    silence_checks(limit);
}

void app_dies_after_one_message(const int k)
{
    slave_until_stop(k);
    app.stop_data();
    const usec limit = stop_control();
    run(limit - 100 * k_ms);
    sim.hold_reports = true;
    const usec back  = limit + (40 + k * 20) * k_ms;
    run(back);
    become_slave(back);
    app.start_data(back + 10 * k_ms);
    run(back + k_ms); // one control=2 is sent
    const usec limit2 = stop_control();
    run(back + (20 + k * 25) * k_ms); // from 1 to 5 packets: with some counts the module holds, with others it has a pending sample
    app.stop_data();
    run(back + 300 * k_ms);
    sim.hold_reports = false;
    run(limit2 + 60 * k_sec);
    check_no_write("after 1 s of silence", limit2);
    check_unfrozen();
}

void master_frozen(const int k)
{
    slave_until_stop(k);
    const usec master = switch_to_master();
    for (const int late : {30, 330, 1030})
    {
        run(master + late * k_ms);
        send_late_packets();
    }
    run(master + 10 * k_sec);
    check_no_write("after the master message", master);
    check_unfrozen();
}

void master_reported_unfrozen(const int k)
{
    slave_until_stop(k, [] { sim.force_unfrozen_reports = true; });
    const usec master = switch_to_master();
    run(master + 330 * k_ms);
    send_late_packets();
    run(master + 10 * k_sec);
    check_no_write("after the master message", master);
}

void master_sim_disabled(const int k)
{
    slave_until_stop(k, [] { sim.set_disabled(true); });
    const usec master = switch_to_master();
    run(master + 330 * k_ms);
    send_late_packets();
    run(master + 2 * k_sec);
    sim.set_disabled(false);
    run(master + 10 * k_sec);
    check_no_write("after the master message", master);
    check_unfrozen();
}

// One control=2, then control=1 before the simulator has reported the freeze.
void master_before_report(const int k)
{
    begin(k, false);
    sim.hold_reports = true;
    app.control      = 2;
    const usec slave = app.next_control;
    app.start_data(slave - 50 * k_ms);
    run(slave + 100 * k_ms);
    check("setup: aircraft is frozen, but not reported", sim.frozen() && !sim.reported.lat_lon_freeze && !sim.reported.alt_freeze && !sim.reported.att_freeze, freeze_text());
    const usec master = switch_to_master();
    run(master + k_ms); // one control=1 is sent
    check("aircraft is unfrozen by the first master message", sim.unfrozen(), freeze_text());
    run(master + 30 * k_ms);
    send_late_packets();
    run(master + 10 * k_sec);
    check_no_write("after the master message", master);
    check_unfrozen();
}

void slave_again_checks(const usec released, const usec slave)
{
    run(slave + 3 * k_sec);
    check_no_old_value(released);
    check_followed(slave);
    check_frozen();
}

void slave_after_silence(const int k)
{
    const usec stop = slave_until_stop(k);
    app.stop_data();
    const usec released = stop_control();
    const usec slave    = stop + 2600 * k_ms;
    run(released + 100 * k_ms);
    send_late_packets();
    run(released + 600 * k_ms);
    send_late_packets();
    become_slave(slave);
    app.start_data(slave - 120 * k_ms);
    run(slave - 2 * k_ms);
    send_late_packets();
    slave_again_checks(released, slave);
}

void slave_after_master(const int k)
{
    slave_until_stop(k);
    const usec master = switch_to_master();
    const usec slave  = master + (3 + k * 2) * 200 * k_ms;
    run(master + 30 * k_ms);
    send_late_packets();
    run(slave - 230 * k_ms); // 30 ms before the last master message
    send_late_packets();
    run(slave - 199 * k_ms);
    app.control = 2;
    app.start_data(slave - 120 * k_ms);
    slave_again_checks(master, slave);
}

void slave_with_stale_reports(const int k)
{
    slave_until_stop(k);
    app.stop_data();
    const usec released = stop_control();
    const usec slave    = released + (60 + k * 20) * k_ms;
    run(released - 100 * k_ms);
    sim.hold_reports = true;
    run(released + 20 * k_ms);
    send_late_packets();
    become_slave(slave);
    app.start_data(slave - 30 * k_ms);
    run(slave + 100 * k_ms);
    sim.hold_reports = false;
    slave_again_checks(released, slave);
}

void slave_after_disabled_master(const int k)
{
    slave_until_stop(k, [] { sim.set_disabled(true); });
    const usec master = switch_to_master();
    const usec slave  = master + 6 * 200 * k_ms;
    run(master + 30 * k_ms);
    send_late_packets();
    run(slave - 230 * k_ms);
    send_late_packets();
    run(slave - 160 * k_ms); // 40 ms after the last master message
    sim.set_disabled(false);
    app.control = 2;
    app.start_data(slave - 120 * k_ms);
    slave_again_checks(master, slave);
}

void slave_master_slave(const int k)
{
    const usec master = slave_until_stop(k);
    const usec slave  = master + (5 + k * 21) * k_ms;
    sim.hold_reports  = true;
    switch_to_master();
    app.next_control = master;
    run(master + k_ms); // control=1 is sent
    become_slave(slave);
    app.start_data(master + 2 * k_ms);
    run(slave + 100 * k_ms);
    sim.hold_reports = false;
    slave_again_checks(master, slave);
}

// The app is master with one more control=1 sent; the next message is control=2, and physics starts up to 195 ms before it.
void handover_checks(const int k)
{
    app.control      = 2;
    const usec slave = app.next_control;
    app.start_data(slave - (195 - k * 19) * k_ms);
    run_label += format("physics %d ms before control=2: ", 195 - k * 19);
    run(slave + 3 * k_sec);
    for (const channel ch : k_channels)
    {
        const auto first = std::find_if(frames.begin(), frames.end(), [=](const frame_record& f) { return f.ch[ch].last > slave; });
        const bool any   = first != frames.end();
        const bool ok    = any && first->t <= slave + 100 * k_ms && first->ch[ch].matches(ch, sec(app.first[ch]), 0.001);
        check(format("held %s is the first new sample", k_channel_names[ch]), ok,
              any ? format("first write %.0f ms after control=2 is from %.3f s, first new sample is from %.3f s", sec(first->t - slave) * 1000, first->ch[ch].ts, sec(app.first[ch])) : std::string("no write"));
    }
    check_followed(slave);
    check_frozen();
}

void handover_first(const int k)
{
    begin(k, false);
    run(app.next_control + k_ms);
    handover_checks(k);
}

void handover_after_slave(const int k)
{
    slave_until_stop(k);
    const usec master = switch_to_master();
    run(master + 1001 * k_ms);
    handover_checks(k);
}

// Only one control=1, so the new data starts 5 ms or more after it.
void handover_after_one_master(const int k)
{
    slave_until_stop(k);
    const usec master = switch_to_master();
    run(master + k_ms);
    handover_checks(k);
}

void frozen_by_something_else(const int)
{
    sim.set_frozen(1);
    app.control = 2;
    begin(0);
    run(10 * k_sec);
    check_no_write("when something else froze the aircraft", -1);
}

void data_stops(const int k)
{
    const usec stop = slave_until_stop(k);
    app.stop_data();
    run(stop + 60 * k_sec);
    for (const channel ch : k_channels)
    {
        const double expected = sec(app.last[ch]);
        int          total = 0, bad = 0, total_written = 0, missing = 0;
        for (const auto& f : frames)
        {
            if (f.t < stop)
                continue;
            ++total_written;
            missing += !f.ch[ch].matches(ch, f.ch[ch].ts, 0.002); // incomplete, or fields from different moments
            if (f.t < stop + k_sec)
                continue;
            ++total;
            bad += !f.ch[ch].matches(ch, expected, 0.0005);
        }
        check(format("%s is written on every frame after the stop", k_channel_names[ch]), total_written > 0 && missing == 0, format("missing on %d of %d frames", missing, total_written));
        check(format("last %s value is held on every frame", k_channel_names[ch]), bad == 0, format("missing on %d of %d frames", bad, total));
    }
    check_final_values();
    check_buffers();
}

// While the data is more than 0.4 s late, every sample goes through the pending slot of the buffer.
void data_late(const int k)
{
    const usec late = slave_until_stop(k);
    app.delay       = 3 * k_sec; // nothing arrives for 3 s, then every packet is 3 s old
    run(late + 30 * k_sec);
    app.stop_data();
    run(late + 35 * k_sec);
    check_final_values();
    check_buffers(70); // 3 s at 20 per second, plus margin
}

void normal_flow(const bool jitter)
{
    app.jitter = jitter;
    begin(0);
    const usec from = app.next_control + 500 * k_ms; // 0.5 s after the first control=2
    run(from + 60 * k_sec);
    for (const channel ch : k_channels)
    {
        const double tolerance = jitter ? 0.020 : 0.002;
        int          total = 0, missing = 0, backwards = 0;
        double       worst = 0, previous = 0;
        for (const auto& f : frames)
        {
            if (f.t < from)
                continue;
            const written& w = f.ch[ch];
            ++total;
            if (!w.matches(ch, w.ts, 0.002)) // incomplete, or fields from different moments
            {
                ++missing;
                continue;
            }
            worst = std::max(worst, std::fabs(w.ts - (sec(f.t) - 0.4)));
            backwards += w.ts < previous - 1e-7;
            previous = w.ts;
        }
        check(format("%s is written on every frame", k_channel_names[ch]), total > 0 && missing == 0, format("missing on %d of %d frames", missing, total));
        check(format("%s is the true value of 0.4 s ago", k_channel_names[ch]), worst <= tolerance, format("off by up to %.1f ms, %.0f ms allowed", worst * 1000, tolerance * 1000));
        check(format("%s never goes backwards", k_channel_names[ch]), backwards == 0, format("%d frames", backwards));
    }
    check_buffers();
}

void flow_steady(const int) { normal_flow(false); }
void flow_jitter(const int) { normal_flow(true); }

// The app writes a str_msg to FSC_EXE and the module reads one, so a smaller area cuts long expressions.
void exe_area_size(const int)
{
    const size_t expected   = sizeof(fsc::protocol::str_msg);
    const size_t area       = fsc_fake_area_sizes()[def_exe];
    const size_t definition = fsc_fake_definition_sizes()[def_exe];
    check("FSC_EXE area has the size of str_msg", area == expected, format("%zu bytes, %zu expected", area, expected));
    check("FSC_EXE definition has the size of str_msg", definition == expected, format("%zu bytes, %zu expected", definition, expected));
}

struct scenario
{
    const char* name;
    int         variants;
    void (*fn)(int k);
};

const scenario k_scenarios[] = {{"1 app silent", 20, app_silent},
                                {"1 app silent, late packets", 20, app_silent_late_packets},
                                {"1 one control=2 then app dies", 10, app_dies_after_one_message},
                                {"2a master, reported frozen", 20, master_frozen},
                                {"2b master, reported not frozen", 20, master_reported_unfrozen},
                                {"2c master, SIM DISABLED", 20, master_sim_disabled},
                                {"2d master before the freeze is reported", 10, master_before_report},
                                {"3a slave after silence", 10, slave_after_silence},
                                {"3b slave after master", 10, slave_after_master},
                                {"3c slave after silence, stale reports", 10, slave_with_stale_reports},
                                {"3d slave after master while SIM DISABLED", 10, slave_after_disabled_master},
                                {"3e slave-master-slave, stale reports", 10, slave_master_slave},
                                {"3f first handover", 10, handover_first},
                                {"3f handover after an earlier slave time", 10, handover_after_slave},
                                {"3f handover right after the master message", 10, handover_after_one_master},
                                {"3g frozen by something else", 1, frozen_by_something_else},
                                {"4+5 data stops, control=2 continues", 20, data_stops},
                                {"5 data late by 3 s", 20, data_late},
                                {"5+6 normal flow, steady", 1, flow_steady},
                                {"5+6 normal flow, jitter", 1, flow_jitter},
                                {"7 size of the FSC_EXE area", 1, exe_area_size}};

// ---------------------------------------------------------------- processes and results

struct child_process
{
    pid_t pid    = -1;
    int   output = -1;
};

struct child_result
{
    bool        clean  = false; // ended normally, not by a crash or a hang
    int         status = 0;
    std::string output;
};

// Starts `body` on a fresh module in a child process, because the module state is global.
child_process start_child(const bool use_standalone, const std::function<void()>& body)
{
    int fds[2];
    (void)fflush(stdout);
    if (pipe(fds) != 0)
        return {};

    const pid_t pid = fork();
    if (pid == 0)
    {
        (void)close(fds[0]);
        report_pipe = fdopen(fds[1], "w");
        if (!report_pipe || !freopen("/dev/null", "w", stdout)) // the module prints to stdout
            _exit(2);
        (void)alarm(60); // a hang ends as a crash
        standalone = use_standalone;
        set_now(0);
        module_init();
        body();
        (void)fclose(report_pipe);
        _exit(0);
    }

    (void)close(fds[1]);
    return {pid, fds[0]};
}

// Waits for the end of a child and returns what it wrote to its pipe.
child_result finish_child(const child_process& child)
{
    child_result result;
    char         chunk[4096];
    ssize_t      size;
    while ((size = read(child.output, chunk, sizeof(chunk))) > 0)
        result.output.append(chunk, static_cast<size_t>(size));
    (void)close(child.output);
    result.clean = child.pid > 0 && waitpid(child.pid, &result.status, 0) == child.pid && result.status == 0;
    return result;
}

const char* tick_name(const bool use_standalone) { return use_standalone ? "Update_StandAlone" : "clock"; }

// One property, over all variants of a scenario.
struct property
{
    std::string what;
    int         bad   = 0;
    int         total = 0;
    std::string first; // detail of the first failure
};

void add_result(std::vector<property>& properties, const std::string& what, const bool ok, const std::string& detail)
{
    auto it = std::find_if(properties.begin(), properties.end(), [&](const property& p) { return p.what == what; });
    if (it == properties.end())
    {
        properties.push_back({what, 0, 0, ""});
        it = properties.end() - 1;
    }
    ++it->total;
    if (!ok && it->bad++ == 0)
        it->first = detail;
}

int run_tests()
{
    const int jobs  = static_cast<int>(std::max(1L, sysconf(_SC_NPROCESSORS_ONLN))); // runs side by side, one per CPU core
    int       total = 0, failed = 0;
    for (const auto& s : k_scenarios)
    {
        for (const bool use_standalone : {false, true})
        {
            std::vector<property>     properties;
            std::deque<child_process> running;
            for (int k = 0, started = 0; k < s.variants; ++k)
            {
                for (; started < std::min(s.variants, k + jobs); ++started)
                    running.push_back(start_child(use_standalone, [&] {
                        s.fn(started);
                        check("only known calculator code", sim.unparsed == 0, format("%d expressions the harness cannot read", sim.unparsed));
                    }));
                const auto child = finish_child(running.front());
                running.pop_front();
                add_result(properties, "run ends without a crash", child.clean, format("variant %d, wait status %d", k, child.status));
                for (size_t begin = 0, end; (end = child.output.find('\n', begin)) != std::string::npos; begin = end + 1)
                {
                    const std::string line = child.output.substr(begin, end - begin);
                    const size_t      tab  = line.find('\t', 2);
                    if (tab != std::string::npos)
                        add_result(properties, line.substr(2, tab - 2), line[0] == '+', line.substr(tab + 1));
                }
            }
            for (const auto& p : properties)
            {
                ++total;
                if (p.bad == 0)
                    continue;
                ++failed;
                const std::string count = s.variants > 1 ? format("failed for %d/%d stop times, first: ", p.bad, p.total) : std::string();
                (void)printf("FAIL: %s %s: %s: %s%s\n", tick_name(use_standalone), s.name, p.what.c_str(), count.c_str(), p.first.c_str());
            }
        }
    }
    if (failed == 0)
        (void)printf("PASS %d\n", total);
    else
        (void)printf("FAILED %d of %d\n", failed, total);
    return failed == 0 ? 0 : 1;
}

// One line per frame and channel: tick, flow, frame, time, channel, then the numbers as sent or "none".
int run_trace()
{
    bool clean = true;
    for (const bool use_standalone : {false, true})
    {
        for (const bool jitter : {false, true})
        {
            const auto child = finish_child(start_child(use_standalone, [=] {
                tracing    = true;
                app.jitter = jitter;
                begin(0);
                run(10 * k_sec);
                for (size_t i = 0; i < frames.size(); ++i)
                    for (const channel ch : k_channels)
                        (void)fprintf(report_pipe, "%s %s %d %.6f %s%s\n", tick_name(use_standalone), jitter ? "jitter" : "steady", static_cast<int>(i), sec(frames[i].t), k_channel_names[ch],
                                      frames[i].ch[ch].mask ? frames[i].ch[ch].text.c_str() : " none");
            }));
            clean            = clean && child.clean;
            (void)fwrite(child.output.data(), 1, child.output.size(), stdout);
        }
    }
    return clean ? 0 : 1;
}
} // namespace bridge_test

// The module's only way to act on the simulator. With a result pointer it is a read, which no scenario uses.
int execute_calculator_code(const char* code, double* number, int*, const char**)
{
    if (!number)
        bridge_test::run_calculator_code(code);
    return 1;
}

int main(const int argc, char** argv)
{
    if (argc == 1)
        return bridge_test::run_tests();
    if (argc == 2 && std::strcmp(argv[1], "--trace") == 0)
        return bridge_test::run_trace();
    (void)fprintf(stderr, "usage: bridge-tests [--trace]\n");
    return 2;
}

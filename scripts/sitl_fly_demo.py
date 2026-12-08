"""Fly the SITL copter so the own aircraft actually moves: GUIDED -> arm -> takeoff -> waypoint loop.

    pip install pymavlink
    python scripts/sitl_fly_demo.py --connect udpin:127.0.0.1:14551 --alt 60 --minutes 5

Works with run_sitl_windows.ps1 (SERIAL1 -> 14551) and with WSL sim_vehicle.py (--out=udp:<win>:14551).
"""
import argparse
import math
import sys
import time

from pymavlink import mavutil


def offset(lat, lng, north_m, east_m):
    r = 6371008.8
    return (lat + math.degrees(north_m / r),
            lng + math.degrees(east_m / (r * math.cos(math.radians(lat)))))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--connect", default="udpin:127.0.0.1:14551")
    ap.add_argument("--alt", type=float, default=60.0)
    ap.add_argument("--radius", type=float, default=1500.0, help="square pattern half size (m)")
    ap.add_argument("--speed", type=float, default=15.0)
    ap.add_argument("--minutes", type=float, default=5.0)
    a = ap.parse_args()

    m = mavutil.mavlink_connection(a.connect, source_system=250)
    print("waiting heartbeat on", a.connect, flush=True)
    t0 = time.time()
    while True:  # wait for the AUTOPILOT heartbeat (ignore GCS / system 0 heartbeats)
        hb = m.recv_match(type="HEARTBEAT", blocking=True, timeout=5)
        if hb and hb.get_srcSystem() != 0 and hb.type != mavutil.mavlink.MAV_TYPE_GCS:
            m.target_system, m.target_component = hb.get_srcSystem(), hb.get_srcComponent()
            break
        if time.time() - t0 > 120:
            sys.exit("no autopilot heartbeat")
    print("heartbeat sys", m.target_system, flush=True)
    m.mav.request_data_stream_send(m.target_system, m.target_component, mavutil.mavlink.MAV_DATA_STREAM_ALL, 5, 1)

    pos = m.recv_match(type="GLOBAL_POSITION_INT", blocking=True, timeout=30)
    home_lat, home_lng = pos.lat / 1e7, pos.lon / 1e7

    def ack_for(cmd, timeout=3.0):
        end_t = time.time() + timeout
        while time.time() < end_t:
            msg = m.recv_match(type=["COMMAND_ACK", "STATUSTEXT"], blocking=True, timeout=0.5)
            if msg is None:
                continue
            if msg.get_type() == "STATUSTEXT":
                print("AP:", msg.text, flush=True)
            elif msg.command == cmd:
                return msg.result
        return None

    deadline = time.time() + 180
    climbing = False
    while time.time() < deadline and not climbing:
        # EKF/GPS need ~20-60 s in SITL before arming is accepted; retry the whole sequence until it climbs
        m.set_mode("GUIDED")
        m.mav.command_long_send(m.target_system, m.target_component,
                                mavutil.mavlink.MAV_CMD_COMPONENT_ARM_DISARM, 0, 1, 0, 0, 0, 0, 0, 0)
        if ack_for(mavutil.mavlink.MAV_CMD_COMPONENT_ARM_DISARM) != 0:
            time.sleep(2)
            continue
        print("armed", flush=True)
        m.mav.command_long_send(m.target_system, m.target_component, mavutil.mavlink.MAV_CMD_NAV_TAKEOFF,
                                0, 0, 0, 0, 0, 0, 0, a.alt)
        print("takeoff ack", ack_for(mavutil.mavlink.MAV_CMD_NAV_TAKEOFF), flush=True)
        t_climb = time.time()
        while time.time() - t_climb < 15:
            p = m.recv_match(type="GLOBAL_POSITION_INT", blocking=True, timeout=2)
            if p and p.relative_alt / 1000 > 3.0:
                climbing = True
                break
    if not climbing:
        sys.exit("could not take off")
    while True:
        p = m.recv_match(type="GLOBAL_POSITION_INT", blocking=True, timeout=10)
        if p and p.relative_alt / 1000 > a.alt * 0.9:
            break
    print("at altitude", flush=True)
    m.mav.command_long_send(m.target_system, m.target_component, mavutil.mavlink.MAV_CMD_DO_CHANGE_SPEED,
                            0, 1, a.speed, -1, 0, 0, 0, 0)

    corners = [(a.radius, 0), (a.radius, a.radius), (-a.radius, a.radius), (-a.radius, -a.radius), (a.radius, -a.radius)]
    end = time.time() + a.minutes * 60
    i = 0
    while time.time() < end:
        lat, lng = offset(home_lat, home_lng, *corners[i % len(corners)])
        m.mav.set_position_target_global_int_send(
            0, m.target_system, m.target_component, mavutil.mavlink.MAV_FRAME_GLOBAL_RELATIVE_ALT_INT,
            0b0000111111111000, int(lat * 1e7), int(lng * 1e7), a.alt, 0, 0, 0, 0, 0, 0, 0, 0)
        print(f"goto {lat:.5f},{lng:.5f}", flush=True)
        t_wp = time.time()
        while time.time() < end and time.time() - t_wp < 300:
            p = m.recv_match(type="GLOBAL_POSITION_INT", blocking=True, timeout=5)
            if p is None:
                continue
            d = math.hypot((p.lat / 1e7 - lat) * 111195, (p.lon / 1e7 - lng) * 111195 * math.cos(math.radians(lat)))
            if d < 30:
                break
        i += 1
    m.set_mode("RTL")
    print("done, RTL", flush=True)


if __name__ == "__main__":
    main()

"""Hold Down = look down: chase camera + thermal camera tilt (sim3d/view_tilt.py)."""
from sim3d import view_tilt as vt


def run(p, held, seconds, dt=0.032):
    for _ in range(int(seconds / dt)):
        p = vt.step_chase_pitch(p, held, dt)
    return p


def test_hold_tilts_down_release_returns_to_rest():
    p = vt.CHASE_REST_PITCH
    p = run(p, True, 0.1)
    assert vt.CHASE_REST_PITCH < p < vt.LOOK_DOWN_PITCH      # smooth, not a jump
    p = run(p, True, 3.0)
    assert p == vt.LOOK_DOWN_PITCH
    p = run(p, False, 3.0)
    assert p == vt.CHASE_REST_PITCH


def test_monotonic_and_bounded():
    p, last = vt.CHASE_REST_PITCH, vt.CHASE_REST_PITCH
    for _ in range(200):
        p = vt.step_chase_pitch(p, True, 0.016)
        assert last <= p <= vt.LOOK_DOWN_PITCH
        last = p
    assert vt.step_chase_pitch(0.3, True, 0.0) == 0.3        # dt 0: no change


def test_thermal_follows_chase_but_never_above_horizon():
    assert vt.thermal_pitch(vt.CHASE_REST_PITCH) == 0.0      # rest: horizon-centred (coredocs 12.4)
    assert vt.thermal_pitch(0.5) == 0.5                      # looking down: same angle as the 3D view
    assert vt.thermal_pitch(vt.LOOK_DOWN_PITCH) == vt.LOOK_DOWN_PITCH

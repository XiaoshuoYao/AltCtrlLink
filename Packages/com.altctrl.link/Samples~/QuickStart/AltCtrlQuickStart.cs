// AltCtrl Link — QuickStart sample.
//
// The smallest thing that exercises the whole chain in both directions:
//
//     board button ──INPUT──▶ Unity ──OUTPUT──▶ board LED
//
// Pair it with any device that announces role "test_device":
//
//   ButtonLed sketch            btn, optional knob, output led   (start here with a board)
//   SensorStream sketch         wave, btn, touch, output led
//   altctrl_fake_device.py      same fields as SensorStream      (no hardware needed)
//
// Press Play, then press Assign in the AltCtrl panel. The button turns the cube green, the knob
// (or the generated wave) spins it, and the LED follows the value sent from here.
//
// The script is written to be read, not reused: every AltCtrl call it makes is one you will make
// in real game code, and there is nothing else in it.

using AltCtrl.Link;
using UnityEngine;

public class AltCtrlQuickStart : MonoBehaviour
{
    [Tooltip("Local name for the slot. Game code reads and writes values through this id.")]
    public string slotId = "wheel";

    [Tooltip("The role baked into the firmware. The example sketches use \"test_device\".")]
    public string role = "test_device";

    [Tooltip("Degrees per second at knob (or wave) = 1.")]
    public float spinSpeed = 180f;

    [Tooltip("Seconds for one full up-down cycle of the LED ramp sent to the device.")]
    public float ledPeriod = 2f;

    GameObject _cube;
    Renderer _renderer;
    AltCtrlSlot _slot;

    long _packetsSeenByEvent;
    float _lastEventSpin;
    int _lastLedSent;

    void Start()
    {
        // 1. Declare what the game needs. This creates no connection and picks no device — it
        //    only tells the panel that a "test_device" is wanted here. Declaring is idempotent,
        //    so re-entering Play mode is safe.
        _slot = AltCtrlLink.DeclareSlot(slotId, role, "QuickStart cube");

        // 2. Show the panel. A human presses Assign; nothing is ever claimed automatically.
        AltCtrlLink.ShowAssignPanel();

        // 3. Optional: react to a device arriving or leaving.
        AltCtrlLink.SlotFilled += OnSlotFilled;
        AltCtrlLink.SlotVacated += OnSlotVacated;

        _cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        _cube.name = "QuickStart Cube";
        _cube.transform.SetParent(transform, false);
        _renderer = _cube.GetComponent<Renderer>();
    }

    void OnDestroy()
    {
        AltCtrlLink.SlotFilled -= OnSlotFilled;
        AltCtrlLink.SlotVacated -= OnSlotVacated;
        if (_slot != null && _slot.Binding != null)
        {
            _slot.Binding.ValuesChanged -= OnValuesChanged;
        }
    }

    // ---- reading inputs: the polling style --------------------------------
    //
    // Ask for a value whenever you want one. Nothing to subscribe to, nothing to unsubscribe
    // from, and no null checks: with no device assigned every getter returns its fallback.

    void Update()
    {
        // The last argument is the fallback for a field the device does not declare, so this reads
        // "knob" if there is one, otherwise "wave", otherwise 0.
        float spin = AltCtrlLink.GetFloat(slotId, "knob", AltCtrlLink.GetFloat(slotId, "wave"));
        bool pressed = AltCtrlLink.GetBool(slotId, "btn");

        _cube.transform.Rotate(Vector3.up, spin * spinSpeed * Time.deltaTime, Space.World);
        _renderer.material.color = pressed ? Color.green : Color.white;

        // ---- writing outputs ---------------------------------------------
        //
        // A slow triangle ramp, plus full brightness while the button is held — so one press
        // closes the loop through the board and back.
        //
        // Setting it every frame is intentional and costs nothing. Set* writes a value cache;
        // the runtime puts a packet on the wire only when the value actually CHANGES (plus a
        // keepalive resend every 250 ms, because OUTPUT is unacknowledged and a dropped packet
        // must not strand the device on a stale value).
        float phase = ledPeriod > 0.01f ? Mathf.PingPong(Time.time / ledPeriod * 2f, 1f) : 0f;
        _lastLedSent = pressed ? 255 : Mathf.RoundToInt(phase * 255f);
        AltCtrlLink.SetInt(slotId, "led", _lastLedSent);
    }

    // ---- reading inputs: the event style ----------------------------------
    //
    // Fires once per accepted INPUT packet without frame polling. It is still a lossy snapshot:
    // guaranteed edges require cumulative counters or positions from firmware.

    void OnSlotFilled(AltCtrlSlot slot)
    {
        if (slot != _slot || slot.Binding == null)
        {
            return;
        }
        _packetsSeenByEvent = 0;
        slot.Binding.ValuesChanged += OnValuesChanged;
        Debug.Log("[QuickStart] " + slot.SlotId + " ready: " + slot.DeviceId + " " +
                  slot.Binding.Schema.Describe());
    }

    void OnSlotVacated(AltCtrlSlot slot)
    {
        if (slot != _slot)
        {
            return;
        }
        // The binding is already gone by now — it is cleared before the event fires — so there
        // is nothing to unsubscribe from; the object is dropped along with the session.
        Debug.Log("[QuickStart] " + slot.SlotId + " vacant" +
                  (string.IsNullOrEmpty(slot.LastError) ? "" : ": " + slot.LastError));
    }

    void OnValuesChanged(AltCtrlBinding binding)
    {
        _packetsSeenByEvent++;
        _lastEventSpin = binding.GetFloat("knob", binding.GetFloat("wave"));
    }

    // ---- on-screen readout ------------------------------------------------

    void OnGUI()
    {
        AltCtrlSlot slot = AltCtrlLink.Slot(slotId);
        string text;
        if (slot != null && slot.IsReady)
        {
            AltCtrlBinding binding = slot.Binding;
            text = string.Format(
                "in : spin {0:F3}  btn {1}  touch {2}\nevent: {3} packets, spin {4:F3}\n" +
                "{5:F1} Hz, accepted {6}, dropped {7}\nout: led {8} -> {9} packet(s) sent",
                AltCtrlLink.GetFloat(slotId, "knob", AltCtrlLink.GetFloat(slotId, "wave")),
                AltCtrlLink.GetBool(slotId, "btn") ? 1 : 0,
                AltCtrlLink.GetInt(slotId, "touch"),
                _packetsSeenByEvent, _lastEventSpin,
                binding.MeasuredHz, binding.PacketsAccepted, binding.PacketsDropped,
                _lastLedSent, binding.OutputPacketsSent);
        }
        else
        {
            text = AltCtrlLink.MissingText + "  — press Assign in the AltCtrl panel (top-left)";
        }

        GUI.Label(new Rect(10f, Screen.height - 90f, 640f, 80f), text);
    }
}

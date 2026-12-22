namespace ApmIa;

/// <summary>The checklist of APM-SOP-DIMS-001 section 5, one line per step. Optional steps apply only in the situation their text names.
/// Lines marked "(done in APM DIMS)" are work this app never does itself: the person ticks them after doing them there.</summary>
static class SopDefaults
{
    static SopStep T(string cat, string code, int sort, string text, bool optional = false) => new(cat, code, text, sort, "tick", optional);

    public static readonly IReadOnlyList<SopStep> Steps =
    [
        T("A1", "A1.1", 1, "Confirm live packets on APM Connect and that the device is not live on the TN portal."),
        T("A1", "A1.2", 2, "Check the 1st IP and Port match the official TN server endpoint."),
        T("A1", "A1.3", 3, "Check the firmware version against the latest TN-compliant release."),
        T("A1", "A1.4", 4, "Check raw data against the AIS-140 protocol: valid NIC packet and GPS fixed."),
        T("A1", "A1.5", 5, "All checks OK but still not live on TN: escalate to the Technical Solutions Head.", true),

        T("A3", "A3.1", 1, "Confirm the device is live on TN and has no live data on APM Connect."),
        T("A3", "A3.2", 2, "Send the standard SMS command to check the device's IP and Port (done in APM DIMS).", true),
        T("A3", "A3.3", 3, "If it does not point to APM, set the APM IP and Port by SMS, then monitor until APM shows data."),
        T("A2", "A2.1", 1, "Check the firmware version for known modem or socket stability bugs."),
        T("A2", "A2.2", 2, "Look at CSQ and internal battery just before each offline event."),
        T("A2", "A2.3", 3, "Read the raw packets around the disconnects and reconnects for resets, power drops or network rejections."),
        T("A2", "A2.4", 4, "Share the findings with the Technical Solutions Head and wait for confirmation before going further."),

        T("B1", "B1.1", 1, "Confirm the main power loss from raw packets and server event logs."),
        T("B1", "B1.2", 2, "Inform the customer or dealer to check power wiring, ignition line and fuse."),
        T("B1", "B1.3", 3, "Power is back (10 V or more) but not live: ask for a video of the device and check the green LED blinking pattern.", true),
        T("B1", "B1.4", 4, "Still not resolved: ask the customer to use a nearby technician or send the device to APM for service.", true),
        new("B1", "B1.5", "Fault attribution.", 5, "choice", false, "Device hardware issue (power is 10 V or more, will not power on)|Vehicle battery or electrical issue (below 10 V)"),

        T("B2", "B2.1", 1, "Confirm from 4 hours of logs that the internal battery is not rising, then inform the customer or dealer and recall the device for service."),

        T("B3", "B3.1", 1, "Monitor whether the device comes back by itself when signal or GPS improves."),
        T("B3", "B3.2", 2, "Check the firmware version and update it by FOTA if outdated (done in APM DIMS)."),
        T("B3", "B3.3", 3, "Confirm the weak-signal category from server logs and raw packets before the stoppage."),

        T("B4", "B4.1", 1, "Ask the Software Team to check the backend listener logs for incoming TCP connections from this IMEI."),
        T("B4", "B4.2", 2, "Send the standard SMS diagnostic command (done in APM DIMS).", true),
        T("B4", "B4.3", 3, "Monitor until the device comes online on the platform."),
        T("B4", "B4.4", 4, "Once online, check the firmware version and update it to the latest (done in APM DIMS)."),

        T("B5", "B5.1", 1, "Inspect the last server logs and raw packets before the stoppage for error flags or odd state changes."),
        T("B5", "B5.2", 2, "Send the standard SMS diagnostic command (done in APM DIMS).", true),
        T("B5", "B5.3", 3, "Check the firmware version and push an update once the unit is reachable (done in APM DIMS)."),

        T("B6", "B6.1", 1, "Confirm from server and APM DIMS records that no data came for more than 10 to 15 days."),
        T("B6", "B6.2", 2, "Send the standard SMS diagnostic command (done in APM DIMS).", true),
        T("B6", "B6.3", 3, "Contact the registered customer and the installing dealer about the vehicle and the device."),
        T("B6", "B6.4", 4, "Issue the formal Letter to Person about the long-inactive unit."),
    ];
}

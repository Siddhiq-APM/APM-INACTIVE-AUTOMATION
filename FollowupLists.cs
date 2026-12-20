namespace ApmIa;

/// <summary>Sub-categories and solutions per main category for the note (from the SOP's issue list). Stored as the exact text; a note may leave both blank.</summary>
public static class FollowupLists
{
    public static readonly IReadOnlyDictionary<string, string[]> Subs = new Dictionary<string, string[]>
    {
        ["A1"] = ["A1.a Wrong 1st IP / Port – not TN server", "A1.b Old firmware – not TN compliant", "A1.c Invalid raw data / NIC packet format", "A1.d GPS not fixed – packets rejected by TN", "A1.e All parameters OK – TN server side issue", "A1.f Customer login ID not issued on TN portal"],
        ["A3"] = ["A3.a Device not pointed to APM (IP / port wrong)", "A3.b APM IP / port set but no data – SIM / network", "A3.c Device sends only to TN server", "A3.d Unknown – SMS check pending"],
        ["A2"] = ["A2.a Modem / socket instability – firmware bug", "A2.b Low CSQ before disconnect", "A2.c Battery voltage drop before disconnect", "A2.d Unknown – raw data diagnosis pending"],
        ["B1"] = ["B1.a Main power 0V – wire disconnected / removed", "B1.b Fuse blown / loose wiring", "B1.c Connected to ignition line (power only with ignition)", "B1.d Main power low (<10V) – vehicle battery weak", "B1.e Vehicle battery removed – under service", "B1.f Power restored – device not powering ON (hardware)", "B1.g Power restored – Green LED (GSM) not blinking", "B1.h Only red LED – PCB board issue"],
        ["B2"] = ["B2.a Battery stuck 3.2–3.5V with main power ON", "B2.b Charging resistor / circuit fault", "B2.c Internal battery 0V / dead"],
        ["B3"] = ["B3.a Low GSM signal (CSQ < 12)", "B3.b Low GPS satellites (< 7) / GPS not fixed", "B3.c Vehicle in no-coverage area / basement", "B3.d SIM network issue – not registering", "B3.e Blue LED unstable – location not fixed", "B3.f Green LED unstable – GSM signal issue", "B3.g Antenna issue"],
        ["B4"] = ["B4.a No packets on APM Connect – device never connected", "B4.b SIM inactive / not activated / expired", "B4.c Device not installed / removed from vehicle", "B4.d Backend listener / TCP connection issue", "B4.e Dealer device not installed"],
        ["B5"] = ["B5.a Stopped after OTA / configuration command", "B5.b No CSQ / GPS evidence – forensic pending", "B5.c Device hang – reset needed", "B5.d Firmware update issue"],
        ["B6"] = ["B6.a Vehicle not in use / parked long term", "B6.b Vehicle sold – new owner not traceable", "B6.c Device removed from vehicle", "B6.d Customer not reachable – letter needed", "B6.e Vehicle under long service / accident"],
        // Issue main categories from the call (workbook v5, "Issue Category & Subcat Master"): not worked out by the app, chosen by the person
        ["C"] = ["C.1 Vehicle under service", "C.2 Vehicle sold", "C.3 Vehicle in trip", "C.4 Vehicle not in use", "C.5 Customer angry / refusing calls", "C.6 Wrong number", "C.7 Call back requested", "C.8 Call not answering", "C.9 Already live", "C.10 Device will check and update later", "C.11 Customer login ID not issued"],
        ["Z"] = ["Z.1 Not yet diagnosed", "Z.2 Waiting for raw data / logs", "Z.3 Waiting for customer response"],
    };

    /// <summary>What kind of action the category needs, and the rule that puts a device in it.</summary>
    public static readonly IReadOnlyDictionary<string, (string Action, string Rule)> Actions = new Dictionary<string, (string, string)>
    {
        ["A1"] = ("Firmware command (FOTA) / escalate", "Reporting live on APM but not live on the TN server."),
        ["A3"] = ("SMS commands", "Live on TN but not live on APM: check by SMS that the device points to APM."),
        ["A2"] = ("Escalate to the Technical Solutions Head", "Keeps dropping offline and coming back."),
        ["B1"] = ("Call customer or dealer", "Main power below 10V or 0V."),
        ["B2"] = ("Call customer or dealer", "Main power on but internal battery stuck at 3.2 to 3.5V."),
        ["B3"] = ("SMS commands", "Data stopped with weak signal (CSQ below 12) or low GPS satellites (below 7)."),
        ["B4"] = ("SMS commands", "No packets, raw data or logs on APM Connect."),
        ["B5"] = ("SMS commands", "Data stopped on both servers with no command and no weak-signal evidence."),
        ["B6"] = ("Call customer or dealer, then letter", "No data on APM and TN for more than 10 to 15 days."),
    };

    public static readonly IReadOnlyDictionary<string, string[]> Solutions = new Dictionary<string, string[]>
    {
        ["A1"] = ["SMS – 1st IP / Port corrected to TN server", "FOTA firmware update pushed", "Raw data / NIC packet checked with protocol", "GPS fix checked in raw data", "Escalated to Technical Solutions Head", "TN portal login ID requested", "Monitoring after correction", "Device live on TN after fix", "No action yet"],
        ["A3"] = ["SMS – status / IP and port checked", "SMS – APM IP / port set", "Device came live on APM", "Customer / dealer informed", "Escalated to Technical Solutions Head", "No action yet"],
        ["A2"] = ["Firmware version checked", "FOTA firmware update pushed", "Pre-offline CSQ & battery audit done", "Raw data diagnosed around disconnect / reconnect", "Escalated to Technical Solutions Head", "Monitoring – waiting for confirmation", "No action yet"],
        ["B1"] = ["Raw data & power-disconnect alert confirmed", "Customer informed – check wiring / fuse / ignition line", "Dealer informed", "Power reconnected by customer", "Fuse / wiring fixed", "Customer video – LED status checked", "Advised vehicle battery check / replacement", "Nearby technician visit arranged", "Device sent to APM for service (RMA)", "Device replaced", "No action yet"],
        ["B2"] = ["4-hour battery log checked", "Customer / dealer informed", "Device recalled to APM for service", "Internal battery replaced", "Charging resistor replaced", "Device replaced", "No action yet"],
        ["B3"] = ["Monitoring – waiting for signal to improve", "SMS network re-attach command sent", "FOTA firmware update pushed", "Logs & raw data confirmed before stoppage", "Customer asked to move vehicle to open area", "SIM checked / replaced", "Antenna checked / replaced", "No action yet"],
        ["B4"] = ["Software team log check requested", "SIM status checked / activated", "SMS diagnostic command sent", "Customer / dealer asked about installation", "Monitoring – device online transition", "FOTA update after device online", "No action yet"],
        ["B5"] = ["Forensic review of last logs & raw data", "SMS reset command sent", "FOTA firmware update pushed", "Customer / dealer informed", "Escalated to Technical Solutions Head", "No action yet"],
        ["B6"] = ["No data > 15 days confirmed (server & DIMS)", "Customer / dealer contacted", "Vehicle & device condition recorded", "Letter to Person issued", "Device removal confirmed", "No action yet"],
        ["C"] = ["Customer called", "Call back scheduled", "SMS sent to customer", "Dealer informed", "Alternate number collected", "Vehicle status updated", "Closed – vehicle sold", "Closed – already live", "TN portal login ID requested", "No action yet"],
        ["Z"] = ["Raw data requested", "Logs requested from software team", "Customer call pending", "Assigned for diagnosis", "No action yet"],
    };
}

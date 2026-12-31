namespace ApmIa;

/// <summary>The value lists of the follow-up form (developer handover, sections 5 and 7). Codes are stored; titles are shown.</summary>
public static class FollowupCodes
{
    public static readonly (string Code, string Title)[] CallOutcomes =
    [
        ("C1", "Connected"), ("C2", "Not answered"), ("C3", "Busy / call cut"), ("C4", "Call back requested"),
        ("C5", "Switched off / not reachable"), ("C6", "Gave another contact"), ("C7", "Wrong / invalid number"), ("C8", "No phone number on record"),
    ];

    public static readonly (string Code, string Title)[] CustomerSaid =
    [
        ("V1", "Will check and update"), ("V2", "Device not working / no location"), ("V3", "Device is working"), ("V4", "Device not fitted / not connected"),
        ("V5", "Vehicle in trip / out of station"), ("V6", "Under service / repair / FC / accident"), ("V7", "Refuses / not supporting"),
        ("V8", "Needs technician / showroom visit"), ("V9", "Battery or power disconnected by customer"), ("V10", "Vehicle sold / owner changed"),
        ("V11", "Vehicle not running / parked"), ("V12", "Unaware of device / no app or login"), ("V13", "Device removed / not needed"),
        ("V14", "Using another GPS vendor"), ("V15", "Wrong vehicle / not our vehicle"),
    ];

    public static readonly string[] DeviceStatus = ["Active / Live", "Dealer Live", "Inactive", "Intermittent"];

    public static readonly string[] PendingStatus =
    [
        "Pending – Customer", "Pending – Dealer", "Pending – Technical Team", "Pending – Service / RMA", "Pending – Monitoring", "Pending – Escalation", "No Pending – Closed",
    ];

    public const string SolvedLive = "Solved – Device Live";
    public const string SolvedLiveTn = "Solved – Device Live on TN";

    public static readonly string[] FinalStatus =
    [
        "Need to Call", "Follow-up in Progress", "Field Visit Required", "Escalated – Technical", "Vehicle Under Service", "Vehicle in Trip",
        "Device Not Connected in Vehicle", "Unable to Contact", SolvedLive, SolvedLiveTn, "Vehicle Sold", "Customer Not Supporting", "Dealer Device Testing - Live", "Return to office for service", "Device Untagged",
    ];
}

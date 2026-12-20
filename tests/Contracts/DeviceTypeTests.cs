using ApmIa;

static class DeviceTypeTests
{
    public static void Run()
    {
        T.Equal(DeviceKind.Neoway, DeviceType.Of("861850061510885"), "8618500 prefix is Neoway");
        T.Equal(DeviceKind.Neoway, DeviceType.Of("8618500"), "the bare prefix is Neoway");
        T.Equal(DeviceKind.Neoway, DeviceType.Of(" 861850061510885 "), "spaces are trimmed");
        T.Equal(DeviceKind.Quicktel, DeviceType.Of("861329084271502"), "any other IMEI is Quicktel");
        T.Equal(DeviceKind.Quicktel, DeviceType.Of(""), "empty is Quicktel");
        T.Equal(DeviceKind.Quicktel, DeviceType.Of(null!), "null is Quicktel");
        T.Equal("Neoway", DeviceType.Name("861850061510885"), "name Neoway");
        T.Equal("Quicktel", DeviceType.Name("861329084271502"), "name Quicktel");
    }
}

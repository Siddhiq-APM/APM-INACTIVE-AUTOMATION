using ApmIa;

static class ImportTests
{
    public static void Run()
    {
        var s = new AppState();
        var r = Imports.ApplyDevicePaste(s, "861329084271502\n861329084271502,TN01AB1234\nimei\n");
        T.Equal(1, r.Value, "first import count");
        T.Equal(1, s.Devices.Count, "one device");
        var before = s.Status["861329084271502"];
        r = Imports.ApplyDevicePaste(s, "861329084271502\n861329082961641");
        T.Equal(1, r.Value, "second import count");
        T.Equal(2, s.Devices.Count, "two devices");
        T.True(ReferenceEquals(before, s.Status["861329084271502"]), "existing status untouched");
        r = Imports.ApplyDevicePaste(s, "12345");
        T.NotNull(r.Error, "bad imei errors");
        T.Equal(2, s.Devices.Count, "devices unchanged");
    }
}

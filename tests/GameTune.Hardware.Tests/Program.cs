using GameTune.Hardware;

// Проверки без железа и без сети: расшифровка памяти, разбор ответов Windows и MSI, сравнение версий, советы.
var checks = new (string Name, Action Check)[]
{
    ("Memory part numbers of popular brands are decoded", Parts),
    ("Memory channels are read from bank and slot labels", Channels),
    ("Windows inventory JSON is parsed", InventoryParse),
    ("MSI answer is parsed, foreign hosts and broken items are skipped", MsiParse),
    ("BIOS: installed 1.A93 is one version behind 7E51v1A94", BiosCompare),
    ("BIOS: date fallback when the version format is unknown", BiosByDate),
    ("Board drivers: AMD chipset version is compared", DriverCompare),
    ("Advice for a 9800X3D on MSI with EXPO off in one channel", AdviceCase),
    ("Advice: Intel 13/14th gen gets the Vmin warning, X3D dual CCD gets chipset advice", PlatformAdvice),
    ("PSU: RTX 5070 + 9800X3D → 650 W", Psu),
    ("Installer is picked from an extracted driver archive", InstallerPick),
};
var failures = 0;
foreach (var (name, check) in checks)
{
    try { check(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{checks.Length - failures}/{checks.Length} checks passed (no hardware or network used).");
return failures == 0 ? 0 : 1;

static void Parts()
{
    Expect(6000, MemoryPartDecoder.Decode("KF560C30BBE-16")!.Mts, "Kingston FURY");
    Expect(30, MemoryPartDecoder.Decode("KF560C30BBE-16")!.Cl, "Kingston CL");
    Expect(3200, MemoryPartDecoder.Decode("KF432C16BB/8")!.Mts, "Kingston DDR4");
    Expect(5600, MemoryPartDecoder.Decode("KVR56U46BS8-16")!.Mts, "Kingston ValueRAM");
    Expect(6000, MemoryPartDecoder.Decode("F5-6000J3038F16G")!.Mts, "G.Skill DDR5");
    Expect(30, MemoryPartDecoder.Decode("F5-6000J3038F16G")!.Cl, "G.Skill CL");
    Expect(3600, MemoryPartDecoder.Decode("F4-3600C16-16GTZNC")!.Mts, "G.Skill DDR4");
    Expect(6000, MemoryPartDecoder.Decode("CMK32GX5M2B6000C30")!.Mts, "Corsair");
    Expect(6000, MemoryPartDecoder.Decode("FF3D532G6000HC30DC01")!.Mts, "Team");
    Expect(6000, MemoryPartDecoder.Decode("AX5U6000C3016G-DCLARBK")!.Mts, "ADATA");
    Expect(null, MemoryPartDecoder.Decode("AX4U360016G18I-DTBKD35")!.Cl, "ADATA DDR4 without C has no CL");
    Expect(6000, MemoryPartDecoder.Decode("CP16G60C36U5B")!.Mts, "Crucial Pro");
    Expect(6000, MemoryPartDecoder.Decode("PVV532G600C36K")!.Mts, "Patriot");
    Expect(null, MemoryPartDecoder.Decode("M425R2GA3BB0-CWMOD"), "Samsung OEM → unknown");
}

static void Channels()
{
    Expect("A", Inventory.ChannelOf("P0 CHANNEL A", "DIMM 1"), "AMD bank");
    Expect("B", Inventory.ChannelOf("BANK 0", "Controller0-ChannelB-DIMM1"), "Intel slot");
    Expect("A", Inventory.ChannelOf("", "DIMM_A2"), "ASUS slot");
    Expect(null, Inventory.ChannelOf("BANK 0", "DIMM 0"), "unknown");
}

static HardwareProfile Sample(string mem, string cpu = "AMD Ryzen 7 9800X3D 8-Core Processor") => Inventory.Parse(""" {"bm":"Micro-Star International Co., Ltd.","bp":"MAG X870 TOMAHAWK WIFI (MS-7E51)","bv":"American Megatrends International, LLC.","bver":"1.A93","bd":"2026-08-28", "cpu":"__CPU__","cores":8,"threads":16,"mem":__MEM__,"slots":4,"bl":true,"sb":false,"tpm":true, "amd":"7.06.02.123","intel":null, "drv":[{"c":"MEDIA","n":"Realtek USB Audio","m":"Realtek","v":"6.3.9600.2391","d":"2025-01-10"}, {"c":"NET","n":"Realtek Gaming 5GbE Family Controller","m":"Realtek","v":"10.70.1202.2025","d":"2025-12-02"}, {"c":"NET","n":"Qualcomm FastConnect 7800 Wi-Fi 7 High Band Simultaneous (HBS) Network Adapter","m":"Qualcomm","v":"3.1.0.1254","d":"2025-02-01"}]} """.Replace("__CPU__", cpu).Replace("__MEM__", mem));


static void InventoryParse()
{
    var p = Sample(Fixtures.TwoSticksOneChannel);
    Expect(BoardVendor.Msi, p.Vendor, "vendor");
    Expect("MAG X870 TOMAHAWK WIFI", p.CleanBoardModel, "clean model");
    Expect(2, p.Memory.Count, "modules");
    Expect(16.0, p.Memory[0].CapacityGb, "16 GB");
    Expect(MemoryKind.Ddr5, p.MemoryKind, "DDR5");
    Expect(6000, p.Memory[0].RatedMts, "rated from part number");
    Expect(true, p.BitLockerOn, "bitlocker");
    Expect(3, p.Drivers.Count, "drivers");
    Expect("MAG-X870-TOMAHAWK-WIFI", VendorSupport.MsiSlug(p.CleanBoardModel), "slug");
}


static void MsiParse()
{
    var files = VendorSupport.ParseMsi(Fixtures.MsiBios);
    Expect(2, files.Count, "two valid files");
    Expect("5F945A9A91B2B313BFE88A9EC317F9F1719E0CFC250260DBA40319F09CAA4908", files[0].Sha256, "sha");
    Expect("- Updated AGESA PI 1.3.0.1f", files[0].Notes, "notes without html");
    Expect(0, VendorSupport.ParseMsi("""{"status":{"code":404},"result":[]}""").Count, "empty result");
}

static void BiosCompare()
{
    var check = VendorSupport.CompareBios(Sample(Fixtures.TwoSticksOneChannel), VendorSupport.ParseMsi(Fixtures.MsiBios));
    Expect("7E51v1A94", check.Latest!.Version, "latest");
    Expect(1, check.NewerCount, "one newer");
    Expect(false, check.UpToDate, "not latest");
}

static void BiosByDate()
{
    var p = Sample(Fixtures.TwoSticksOneChannel) with { BiosVersion = "Custom-XYZ", BiosDate = new DateTime(2026, 9, 1) };
    var check = VendorSupport.CompareBios(p, VendorSupport.ParseMsi(Fixtures.MsiBios));
    Expect(1, check.NewerCount, "only the December one is newer by date");
}

static void DriverCompare()
{
    const string drivers = """{"result":{"downloads":{"System & Chipset Drivers":[{"download_title":"AMD Chipset Driver","download_version":"8.03.25.247","download_release":"2026-09-18","download_url":"https://download.msi.com/dvr_exe/mb/amd_chipset_drivers_am4_am5.zip","download_size":74674376,"os":"Win10 64,Win11 64"}], "On-Board VGA Drivers":[{"download_title":"AMD Graphics Drivers","download_version":"25.10.36","download_release":"2025-12-26","download_url":"https://download.msi.com/dvr_exe/mb/amd_vga_driver_am5.zip","download_size":1,"os":"Win11 64"}]}}}""";
    var checks = VendorSupport.CompareDrivers(Sample(Fixtures.TwoSticksOneChannel), VendorSupport.ParseMsi(drivers), 26100);
    var chipset = checks.Single(c => c.File.Title == "AMD Chipset Driver");
    Expect(DriverStatus.UpdateAvailable, chipset.Status, "chipset newer on site");
    Expect("7.06.02.123", chipset.InstalledVersion, "installed chipset");
    Expect(DriverStatus.Unknown, checks.Single(c => c.File.Title == "AMD Graphics Drivers").Status, "not comparable");
    Expect(DriverStatus.UpdateAvailable, checks[0].Status, "updates first");
}

static void AdviceCase()
{
    var p = Sample(Fixtures.TwoSticksOneChannel);
    var bios = VendorSupport.CompareBios(p, VendorSupport.ParseMsi(Fixtures.MsiBios));
    var advice = Advisor.Evaluate(p with { GpuName = "NVIDIA GeForce RTX 5070", GpuPowerLimitW = 250, ResizableBar = false }, bios);
    var keys = advice.Select(a => a.Key).ToHashSet();
    foreach (var key in new[] { "BiosUpdate", "BitLocker", "RebarOff", "SecureBootOff", "X3dTuning", "MemProfileOff", "MemSingleChannel", "MemAm5Sweet", "Psu", "Connector12V", "Am5Agesa" })
        Expect(true, keys.Contains(key), "has " + key);
    Expect(false, keys.Contains("IntelVmin"), "no Intel advice on AMD");
    Expect(false, keys.Contains("X3dDual"), "9800X3D is single CCD");
    Expect(false, keys.Contains("AmdChipsetMissing"), "chipset installed");
    var expo = advice.Single(a => a.Key == "MemProfileOff");
    Expect("4800", expo.Args[0], "current"); Expect("6000", expo.Args[1], "rated"); Expect("EXPO", expo.Args[2], "EXPO on AMD");
    Expect(AdviceLevel.Critical, advice.Single(a => a.Key == "MemSingleChannel").Level, "single channel is critical");
}

static void PlatformAdvice()
{
    const string twoChannels = """[{"slot":"Controller0-ChannelA-DIMM1","bank":"BANK 0","mf":"G.Skill","pn":"F5-6400J3239G16G","cap":17179869184,"sp":4800,"cs":6400,"ty":34,"mv":1400}, {"slot":"Controller0-ChannelB-DIMM1","bank":"BANK 2","mf":"G.Skill","pn":"F5-6400J3239G16G","cap":17179869184,"sp":4800,"cs":6400,"ty":34,"mv":1400}]""";
    var intel = Advisor.Evaluate(Sample(twoChannels, "13th Gen Intel(R) Core(TM) i9-13900K"), null);
    var keys = intel.Select(a => a.Key).ToHashSet();
    Expect(true, keys.Contains("IntelVmin"), "Vmin");
    Expect(true, keys.Contains("PowerIntelDefaults"), "Intel defaults");
    Expect(true, keys.Contains("MemProfileOn"), "XMP on");
    Expect(false, keys.Contains("MemSingleChannel"), "dual channel ok");
    Expect(Platform.Intel12To14, Advisor.PlatformOf(Sample(twoChannels, "13th Gen Intel(R) Core(TM) i9-13900K")), "platform");
    Expect(true, Advisor.Evaluate(Sample(twoChannels, "AMD Ryzen 9 7950X3D 16-Core Processor"), null).Any(a => a.Key == "X3dDual"), "7950X3D");
}

static void Psu()
{
    Expect(650, Advisor.RecommendedPsu(250, 162), "5070 + 9800X3D");
    Expect(162, Advisor.CpuPackageWatts("AMD Ryzen 9 9900X 12-Core Processor"), "9900X is 120 W TDP");
    Expect(88, Advisor.CpuPackageWatts("AMD Ryzen 7 9700X 8-Core Processor"), "9700X 65 W");
    Expect(253, Advisor.CpuPackageWatts("13th Gen Intel(R) Core(TM) i9-13900K"), "i9 K");
}

static void InstallerPick()
{
    var root = Path.Combine(Path.GetTempPath(), "gt-hw-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(Path.Combine(root, "AMD", "Packages"));
        File.WriteAllText(Path.Combine(root, "AMD", "Packages", "helper.exe"), "");
        File.WriteAllText(Path.Combine(root, "AMD", "AMD_Chipset_Software.exe"), "");
        var found = typeof(FirmwareFiles).GetMethod("FindInstaller", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [root]) as string;
        Expect("AMD_Chipset_Software.exe", Path.GetFileName(found), "chipset installer");
        File.WriteAllText(Path.Combine(root, "setup.exe"), "");
        found = typeof(FirmwareFiles).GetMethod("FindInstaller", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [root]) as string;
        Expect("setup.exe", Path.GetFileName(found), "setup wins");
    }
    finally { Directory.Delete(root, true); }
}

static void Expect<T>(T expected, T actual, string what)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
}

static class Fixtures
{
    public const string TwoSticksOneChannel = """[{"slot":"DIMM 0","bank":"P0 CHANNEL A","mf":"Kingston","pn":"KF560C30BBE-16","cap":17179869184,"sp":4800,"cs":4800,"ty":34,"mv":1100}, {"slot":"DIMM 1","bank":"P0 CHANNEL A","mf":"Kingston","pn":"KF560C30BBE-16","cap":17179869184,"sp":4800,"cs":4800,"ty":34,"mv":1100}]""";
    public const string MsiBios = """{"status":{"code":200},"result":{"category":"mb","title":"MAG X870 TOMAHAWK WIFI","downloads":{ "AMI BIOS":[{"download_id":87220,"download_version":"7E51v1A94","download_release":"2026-12-02","download_url":"https://download.msi.com/bos_exe/mb/7E51v1A94.zip", "download_size":16321678,"download_sha256":"SHA-256:5f945a9a91b2b313bfe88a9ec317f9f1719e0cfc250260dba40319f09caa4908<br>","download_description":"- Updated AGESA PI 1.3.0.1f<br>","os":false}, {"download_id":85734,"download_version":"7E51v1A93","download_release":"2026-09-03","download_url":"https://download.msi.com/bos_exe/mb/7E51v1A93.zip","download_size":16274134,"os":false}, {"download_version":"evil","download_release":"2026-12-12","download_url":"https://evil.example.com/x.zip"}, "not an object"], "type_title":["AMI BIOS"],"os":["Win11 64"]}}}""";
}

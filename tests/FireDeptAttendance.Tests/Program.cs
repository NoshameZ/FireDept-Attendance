// Headless self-test of FireDeptAttendance.Core (runs on Linux/Windows; no UI).
// Usage: dotnet run --project tests/FireDeptAttendance.Tests [path-to-existing-fire_dept.db]
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using FireDeptAttendance.Core;

if (args.Length == 4 && args[0] == "--export")   // --export <db> <quarterId> <out.xlsx>
{
    using var edb = new Database(args[1]);
    ExcelExporter.ExportQuarterWorkbook(edb, args[3], new List<long> { long.Parse(args[2]) }, false, true);
    return 0;
}

int failures = 0, passed = 0;
void Check(bool cond, string name)
{
    if (cond) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else { failures++; Console.WriteLine($"  FAIL  {name}"); }
}
void Throws<T>(Action a, string name) where T : Exception
{
    try { a(); Check(false, name + " (no exception)"); }
    catch (T) { Check(true, name); }
    catch (Exception e) { Check(false, $"{name} (wrong exception {e.GetType().Name}: {e.Message})"); }
}

var work = Path.Combine(Path.GetTempPath(), "fdtest_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(work);
Console.WriteLine($"Work dir: {work}");

// ---- legacy migration -------------------------------------------------------
var legacy = Path.Combine(work, "legacy");
Directory.CreateDirectory(legacy);
var srcDb = args.Length > 0 ? args[0] : null;
if (srcDb != null && File.Exists(srcDb))
{
    File.Copy(srcDb, Path.Combine(legacy, "fire_dept.db"));
    var srcSettings = Path.Combine(Path.GetDirectoryName(srcDb)!, "settings.json");
    if (File.Exists(srcSettings)) File.Copy(srcSettings, Path.Combine(legacy, "settings.json"));
}
else
{
    // CI: no real database available — create an empty legacy DB (schema only).
    using (new Database(Path.Combine(legacy, "fire_dept.db"))) { }
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    srcDb = null;
}
// Empty databases are deliberately skipped by the migration, so make sure this one has a record.
using (var ldb = new Database(Path.Combine(legacy, "fire_dept.db")))
    if (ldb.GetMembers().Count == 0) ldb.AddMember("Legacy", "Member", "", "", false, "");
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
File.WriteAllBytes(Path.Combine(legacy, "signature.png"), TinyPng());
var data = Path.Combine(work, "data");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", data);
Console.WriteLine("[Migration]");
var copied = AppPaths.MigrateLegacyData(legacy);
Check(AppPaths.DataDir == data, "FIREDEPT_DATA_DIR override");
Check(File.Exists(Path.Combine(data, "signature.png")), "signature copied");
Check(File.Exists(AppPaths.DbPath), "db copied");
var copied2 = AppPaths.MigrateLegacyData(legacy);
Check(copied2.Count == 0, "migration does not overwrite existing data");

// ---- settings -----------------------------------------------------------------
Console.WriteLine("[Settings]");
var s = AppSettings.Load(data);
Check(AppSettings.IsHex(s.Accent), "accent is hex");
s.RateInTown = 15; s.RateOutOfTown = 30; s.RateMeetings = 10;
s.CallLocations["Structure Fire"] = "Station 1";
s.AddUserWord("Cosper");
s.Save();
var s2 = AppSettings.Load(data);
Check(s2.RateInTown == 15 && s2.RateOutOfTown == 30 && s2.RateMeetings == 10, "rates round-trip");
Check(s2.CallLocations.TryGetValue("Structure Fire", out var loc) && loc == "Station 1", "call locations round-trip");
Check(s2.UserWords.Contains("Cosper"), "user words round-trip");
var raw = File.ReadAllText(Path.Combine(data, "settings.json"));
Check(raw.Contains("\"rates\"") && raw.Contains("\"out_of_town\""), "python-compatible json keys");

// ---- dates --------------------------------------------------------------------
Console.WriteLine("[Dates]");
Check(DateUtil.UsToIso("03/09/2025") == "2025-03-09", "UsToIso MM/DD/YYYY");
Check(DateUtil.UsToIso("3/9/2025") == "2025-03-09", "UsToIso M/D/YYYY");
Check(DateUtil.IsoToUs("2025-03-09") == "03/09/2025", "IsoToUs");
Throws<FormatException>(() => DateUtil.UsToIso("13/40/2025"), "invalid date rejected");
Check(DateUtil.FormatServiceTime("2020-01-01", "2025-02-02") == "5 years, 1 month, 1 day", "service time format");
Check(DateUtil.MilestoneEmblem("2015-01-01", "2025-06-01").Years == 10, "10-year milestone");

// ---- database -----------------------------------------------------------------
Console.WriteLine("[Database]");
using var db = new Database(AppPaths.DbPath);
var m1 = db.AddMember("John", "Smith", "Q", "Jack", true, "12");
var m2 = db.AddMember("Jane", "Doe", "", "", true, "7");
var m3 = db.AddMember("Old", "Timer", "", "", false, "");
Check(db.GetMember(m1)!.Name.Contains("Smith"), "member name formatted");
Check(db.GetMembers(search: "jack").Any(m => m.Id == m1), "member search by nickname");
Check(db.CountActiveMembers() >= 2, "active count");
db.UpdateMemberDates(m1, "2015-04-01", "");
db.UpdateMemberDates(m3, "2010-01-01", "2024-06-30");
Throws<ValidationException>(() => db.AddMember("", "NoFirst"), "first name required");

var call1 = db.AddEvent("call", "2025-02-10", "Main St", "Structure Fire", "out_of_town", 2);
var call2 = db.AddEvent("call", "2025-03-15", "Elm", "EMS Assist", "in_town", 1);
var meet = db.AddEvent("meeting", "2025-01-08", "Station 1", "", null, 3);
Check(db.GetEvent(meet)!.CallMultiplier == 1 && db.GetEvent(meet)!.CallCategory == null, "meeting normalized");
Throws<ValidationException>(() => db.AddEvent("call", "2025-02-10", "x", "", null), "call needs category");
Throws<ValidationException>(() => db.AddEvent("call", "02/10/2025", "x", "", "in_town"), "event date must be ISO");
var q1 = db.GetOrCreateQuarter(2025, 1);
Check(db.GetEvent(call1)!.QuarterId == q1, "quarter derived from date");
db.SaveEventAttendance(call1, new Dictionary<long, bool> { [m1] = true, [m2] = true });
db.SaveEventAttendance(call2, new Dictionary<long, bool> { [m1] = true });
db.SaveEventAttendance(meet, new Dictionary<long, bool> { [m1] = true, [m2] = false });
Check(db.CountEventAttendees(call1) == 2, "attendee count");
var acc = db.AccountingStats(q1);
Check(acc.OutOfTown.Count == 1 && acc.OutOfTown.Attendees == 4, "accounting out-of-town weighted (2 x2)");
Check(acc.InTown.Attendees == 1 && acc.Meetings.Attendees == 1, "accounting in-town/meetings");
var ms = db.MemberStats(m1, q1);
Check(ms.MeetingsAttended == 1 && ms.TotalOutOfTown == 2, "member stats weighted");
var tot = db.MemberAttendanceTotals(m1);
Check(tot.MeetingsAttended == 1 && tot.CallsAttended == 3, "member totals weighted");
var ov = db.EventsOverview(q1);
Check(ov.TotalMeetings == 1 && ov.TotalCalls == 2 && ov.TotalCallCredits == 3, "events overview");
Check(db.GetDistinctCallTypes().Contains("Structure Fire"), "distinct call types");
// move event across quarters
db.UpdateEvent(call2, eventDate: "2025-04-02");
Check(db.GetEvent(call2)!.QuarterId == db.GetOrCreateQuarter(2025, 2), "update moves quarter");
Check(db.GetMembersForEvent("2025-02-10").All(m => m.Id != m3), "inactive-before-date member excluded");
for (int i = 0; i < 5; i++) db.AddEvent("meeting", $"2025-02-0{i + 1}", "Station 1");
Throws<ValidationException>(() => db.AddEvent("meeting", "2025-03-01", "Station 1"), "6 meetings/quarter limit");

// minutes
var body = new List<List<RichRun>> { new() { new RichRun { Text = "Opened at ", }, new RichRun { Text = "7pm", Bold = true } },
                                     new() { new RichRun { Text = "Adjourned", Italic = true, Underline = true } } };
var enc = RichTextModel.Encode(body);
db.SaveEventMinutes(meet, enc);
var back = RichTextModel.Parse(db.GetEventMinutes(meet));
Check(back.Count == 2 && back[0][1].Bold && back[1][0].Italic && back[1][0].Underline, "rich minutes round-trip");
Check(RichTextModel.IsEmpty("") && !RichTextModel.IsEmpty(enc), "IsEmpty");
var sub = RichTextModel.Substitute(RichTextModel.Parse(AppSettings.DefaultHeader),
    RichTextModel.Placeholders(5, "2025-01-08", "Station 1"));
var plain = RichTextModel.ToPlain(sub);
Check(plain.Contains("01/08/2025") && plain.Contains("Station 1") && plain.Contains("5"), "placeholder substitution");

// ---- exports ------------------------------------------------------------------
Console.WriteLine("[Excel]");
var xlsx = Path.Combine(work, "report.xlsx");
ExcelExporter.ExportQuarterWorkbook(db, xlsx, new List<long> { q1 }, false, true);
using (var wb = new XLWorkbook(xlsx))
{
    var names = wb.Worksheets.Select(w => w.Name).ToList();
    Console.WriteLine("    sheets: " + string.Join(", ", names));
    Check(names.Count >= 2, "workbook has summary + detail sheets");
    Check(names.Any(n => n.Contains("Roster", StringComparison.OrdinalIgnoreCase)), "roster sheet included");
}
Console.WriteLine("[Excel call-type header]");
Check(ExcelExporter.EventHeaderLabel(new Event { EventType = "call", Title = " Smoke Alarm ", CallCategory = "in_town" }) == "Smoke Alarm",
      "call header shows call type");
Check(ExcelExporter.EventHeaderLabel(new Event { EventType = "call", Title = "Structure Fire", CallCategory = "out_of_town", CallMultiplier = 2 }) == "Structure Fire  x2",
      "call header keeps multiplier suffix");
Check(ExcelExporter.EventHeaderLabel(new Event { EventType = "call", Title = "", CallCategory = "in_town" }) == "Call (In-Town)",
      "untyped in-town call falls back");
Check(ExcelExporter.EventHeaderLabel(new Event { EventType = "call", Title = "  ", CallCategory = "out_of_town", CallMultiplier = 3 }) == "Call (Out-of-Town)  x3",
      "untyped out-of-town call falls back");
Check(ExcelExporter.EventHeaderLabel(new Event { EventType = "meeting", Title = "Whatever" }) == "Meeting", "meeting header unchanged");
{
    var tdb = Path.Combine(work, "calltype.db");
    using (var cdb = new Database(tdb))
    {
        var tq = cdb.GetOrCreateQuarter(2025, 1);
        cdb.AddEvent("call", "2025-02-11", "Main", "Smoke Alarm", "in_town", 1);
        cdb.AddEvent("call", "2025-02-12", "Elm", "", "in_town", 1);
        cdb.AddEvent("call", "2025-02-13", "Hwy 9", "Mutual Aid - Structure Fire Second Alarm", "out_of_town", 2);
        var cx = Path.Combine(work, "calltype.xlsx");
        ExcelExporter.ExportQuarterWorkbook(cdb, cx, new List<long> { tq }, false, true);
        using var cwb = new XLWorkbook(cx);
        var inT = cwb.Worksheets.First(w => w.Name.Contains("In-Town"));
        var outT = cwb.Worksheets.First(w => w.Name.Contains("Out-of-Town"));
        var inRow = inT.Row(4).CellsUsed().Select(c => c.GetString()).ToList();
        var outRow = outT.Row(4).CellsUsed().Select(c => c.GetString()).ToList();
        Check(inRow.Contains("Smoke Alarm") && inRow.Contains("Call (In-Town)"), "in-town sheet row 4: " + string.Join(" | ", inRow));
        Check(outRow.Contains("Mutual Aid - Structure Fire Second Alarm  x2"), "out-of-town sheet row 4: " + string.Join(" | ", outRow));
        Check(inT.Cell(4, 2).Style.Alignment.WrapText && outT.Row(4).Height > 16, "long call types wrap with taller row");
    }
}
Console.WriteLine("[Duplicates]");
{
    using var ddb = new Database(Path.Combine(work, "dups.db"));
    var a1 = ddb.AddMember("Al", "One"); var a2 = ddb.AddMember("Bo", "Two"); var a3 = ddb.AddMember("Cy", "Three");
    long Call(string date, string loc, string type, string cat, int mult, params long[] who)
    {
        var id = ddb.AddEvent("call", date, loc, type, cat, mult);
        ddb.SaveEventAttendance(id, who.ToDictionary(w => w, _ => true));
        return id;
    }
    var e1 = Call("2025-01-05", "123 Main St", "Smoke Alarm", "in_town", 1, a1, a2);
    var e2 = Call("2025-02-07", "  123   MAIN st ", "smoke   alarm", "out_of_town", 3, a2, a1);  // case/space/cat/mult differ
    var e3 = Call("2025-01-06", "123 Main St", "Smoke Alarm", "in_town", 1, a1, a2, a3);       // different attendees
    var e4 = Call("2025-01-07", "123 Main St", "Structure Fire", "in_town", 1, a1, a2);        // different call type
    var e5 = Call("2025-01-08", "9 Elm St", "Smoke Alarm", "in_town", 1, a1, a2);              // different location
    var b1 = Call("2025-03-01", "", "", "in_town", 1, a1);                                      // blank loc + type
    var b2 = Call("2025-03-02", " ", "", "in_town", 1, a1);
    var m1d = ddb.AddEvent("meeting", "2025-01-09", "Station", "Meetings", null, 1);
    ddb.SaveEventAttendance(m1d, new Dictionary<long, bool> { [a1] = true });
    var m2d = ddb.AddEvent("meeting", "2025-02-09", "Station", "Meetings", null, 1);
    ddb.SaveEventAttendance(m2d, new Dictionary<long, bool> { [a1] = true, [a2] = false });

    Check(DuplicateDetector.Normalize("  Smoke \t  ALARM ") == "smoke alarm", "normalize trims, collapses whitespace, lowercases");
    var exact = DuplicateDetector.FindMatches(ddb, "call", "123 Main St", "Smoke Alarm", new long[] { a2, a1 });
    Check(exact.Select(e => e.Id).OrderBy(i => i).SequenceEqual(new[] { e1, e2 }), "exact match (and case/whitespace variant) found");
    var caseWs = DuplicateDetector.FindMatches(ddb, "call", "123 MAIN ST   ", "  SMOKE ALARM", new long[] { a1, a2 });
    Check(caseWs.Count == 2, "case and whitespace differences still match");
    Check(DuplicateDetector.FindMatches(ddb, "call", "123 Main St", "Smoke Alarm", new long[] { a1 }).Count == 0, "different attendee set does not match");
    Check(DuplicateDetector.FindMatches(ddb, "call", "123 Main St", "Vehicle Fire", new long[] { a1, a2 }).Count == 0, "different call type does not match");
    Check(DuplicateDetector.FindMatches(ddb, "call", "77 Oak Ave", "Smoke Alarm", new long[] { a1, a2 }).Count == 0, "different location does not match");
    var self = DuplicateDetector.FindMatches(ddb, "call", "123 Main St", "Smoke Alarm", new long[] { a1, a2, a3 }, e3);
    Check(self.Count == 0, "editing an event never matches itself");
    var selfE1 = DuplicateDetector.FindMatches(ddb, "call", "123 Main St", "Smoke Alarm", new long[] { a1, a2 }, e1);
    Check(selfE1.Count == 1 && selfE1[0].Id == e2, "editing e1 still finds its real twin e2 only");
    Check(DuplicateDetector.FindMatches(ddb, "meeting", "Station", "Meetings", new long[] { a1 }).Count == 0, "meetings are ignored (save-time)");
    Check(DuplicateDetector.FindMatches(ddb, "call", "", "  ", new long[] { a1 }).Count == 0, "blank location + call type skipped");
    var groups = DuplicateDetector.FindAllGroups(ddb);
    Check(groups.Count == 1 && groups[0].Select(e => e.Id).SequenceEqual(new[] { e1, e2 }),
          $"full scan groups only e1+e2 (groups: {groups.Count}; meetings, blanks, e3-e5 excluded)");
    var e6 = Call("2025-04-01", "9 elm st", "SMOKE ALARM", "in_town", 2, a1, a2);
    groups = DuplicateDetector.FindAllGroups(ddb);
    Check(groups.Count == 2 && groups[1].Select(e => e.Id).SequenceEqual(new[] { e5, e6 }), "full scan returns separate groups ordered by date");
    var desc = DuplicateDetector.Describe(ddb.GetEvent(e2)!, 2);
    Check(desc.Contains("02/07/2025") && desc.Contains("Out-of-Town") && desc.Contains("2 attending"), "describe: " + desc);
    _ = b1; _ = b2; _ = e4;
}
if (srcDb != null)
{
    using var rdb = new Database(Path.Combine(legacy, "fire_dept.db"));   // copy of the real DB; read-only use
    var rg = DuplicateDetector.FindAllGroups(rdb);
    Console.WriteLine($"    real DB: {rg.Count} duplicate group(s), {rg.Sum(g => g.Count)} runs");
    var rc = rdb.AttendeeCountsByEvent();
    foreach (var g in rg.Take(10))
        Console.WriteLine("      group: " + string.Join("  ||  ", g.Select(e => DuplicateDetector.Describe(e, rc.GetValueOrDefault(e.Id)))));
}
var xlsxAll = Path.Combine(work, "all.xlsx");
ExcelExporter.ExportQuarterWorkbook(db, xlsxAll, null, true, false);
Check(File.Exists(xlsxAll), "all-quarters export");

Console.WriteLine("[Docx]");
var docx = Path.Combine(work, "minutes.docx");
var footer = RichTextModel.Parse(AppSettings.DefaultFooter);
footer.Add(new List<RichRun> { new RichRun { IsImage = true } });
DocxExporter.ExportMinutes(docx, sub, back, footer, Path.Combine(data, "signature.png"));
using (var wd = WordprocessingDocument.Open(docx, false))
{
    var text = wd.MainDocumentPart!.Document.Body!.InnerText;
    Check(text.Contains("MEETING MINUTES") && text.Contains("Adjourned"), "docx text content");
    Check(wd.MainDocumentPart.ImageParts.Any(), "docx has signature image");
}
var summary = DocxExporter.ExportQuarterMinutes(db, q1, work, s.MinutesHeader, s.MinutesFooter, null);
Check(summary.TotalMeetings == 6 && summary.Exported == 6 && summary.Blank == 5, $"quarter minutes export ({summary.Exported}/{summary.TotalMeetings}, blank {summary.Blank})");
Check(Directory.GetFiles(summary.Folder, "*.docx").Length == 6, "6 docx files on disk");

// ---- tab characters in minutes ---------------------------------------------------
Console.WriteLine("[Tabs]");
var tabParas = new List<List<RichRun>>
{
    new() { new RichRun { Text = "\tIndented first line" } },
    new() { new RichRun { Text = "Item\tValue", Bold = true }, new RichRun { Text = "\t\tend", Italic = true } },
    new(),
    new() { new RichRun { Text = "\t" } },
};
var tabEnc = RichTextModel.Encode(tabParas);
var tabBack = RichTextModel.Parse(tabEnc);
Check(tabBack.Count == 4 && tabBack[0][0].Text == "\tIndented first line" && tabBack[1][0].Text == "Item\tValue" &&
      tabBack[1][0].Bold && tabBack[1][1].Text == "\t\tend" && tabBack[1][1].Italic && tabBack[3][0].Text == "\t",
    "tabs round-trip through rich-v1 save/load");
Check(RichTextModel.Parse("{\"format\": \"rich-v1\", \"paras\": [[{\"t\": \"\\tA\\tB\", \"b\": 0, \"i\": 0, \"u\": 0}]]}")[0][0].Text == "\tA\tB",
    "Python-written escaped tabs load");
Check(RichTextModel.Parse("line1\n\tline2")[1][0].Text == "\tline2", "tabs kept in legacy plain-text minutes");
Check(RichTextModel.ToPlain(tabBack) == "\tIndented first line\nItem\tValue\t\tend\n\n\t", "tabs kept in .txt export");
Check(!RichTextModel.IsEmpty(tabEnc) && RichTextModel.IsEmpty(RichTextModel.Encode(new() { new() { new RichRun { Text = "\t\t" } } })),
    "tab-only minutes count as empty");
var subTab = RichTextModel.Substitute(RichTextModel.Parse("{date}\t{location}"), RichTextModel.Placeholders(3, "2025-02-03", "Station 1"));
Check(subTab[0][0].Text == "02/03/2025\tStation 1", "placeholders substituted around tabs");
var tabDocx = Path.Combine(work, "tabs.docx");
DocxExporter.ExportMinutes(tabDocx, new() { new() }, tabParas, new() { new() });
using (var wd = WordprocessingDocument.Open(tabDocx, false))
{
    var b = wd.MainDocumentPart!.Document.Body!;
    var tabsInDoc = b.Descendants<DocumentFormat.OpenXml.Wordprocessing.TabChar>().Count();
    var texts = b.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Select(t => t.Text).ToList();
    Check(tabsInDoc == 5, $"docx has one <w:tab/> per tab character ({tabsInDoc})");
    Check(texts.All(t => !t.Contains('\t')) && texts.Contains("Indented first line") && texts.Contains("Item") &&
          texts.Contains("Value") && texts.Contains("end"), "docx text split around tabs, no raw tabs");
    var boldRun = b.Descendants<DocumentFormat.OpenXml.Wordprocessing.Run>()
        .First(r => r.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>().Any(t => t.Text == "Item"));
    Check(boldRun.RunProperties?.Bold != null && boldRun.Elements<DocumentFormat.OpenXml.Wordprocessing.TabChar>().Count() == 1,
        "tab stays inside its formatted run");
}
// ---- page layout shared by the exporter and the on-screen page view -----------------------
Console.WriteLine("[Page layout]");
Check(MinutesPageLayout.PageWidthInches == 8.5 && MinutesPageLayout.PageHeightInches == 11 &&
      MinutesPageLayout.MarginInches == 1 && MinutesPageLayout.ContentWidthInches == 6.5 &&
      MinutesPageLayout.TopMarginInches == 0.5 && MinutesPageLayout.ContentHeightInches == 9.5 &&
      MinutesPageLayout.HeaderDistanceTwips <= MinutesPageLayout.TopMarginTwips,
    "layout constants: Letter, 0.5in top / 1in side+bottom margins, 6.5x9.5in text area");
void CheckLayout(string file, string what)
{
    using var wd = WordprocessingDocument.Open(file, false);
    var main = wd.MainDocumentPart!;
    var sect = main.Document.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.SectionProperties>().LastOrDefault();
    var size = sect?.GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.PageSize>();
    var mar = sect?.GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.PageMargin>();
    Check(size != null && size.Width?.Value == MinutesPageLayout.PageWidthTwips && size.Height?.Value == MinutesPageLayout.PageHeightTwips,
        $"{what}: page size matches layout");
    Check(mar != null && mar.Top?.Value == 720 && mar.Top?.Value == MinutesPageLayout.TopMarginTwips,
        $"{what}: top margin is 0.5in (720 twips)");
    Check(mar != null && mar.Bottom?.Value == MinutesPageLayout.MarginTwips &&
          mar.Left?.Value == MinutesPageLayout.MarginTwips && mar.Right?.Value == MinutesPageLayout.MarginTwips,
        $"{what}: margins match layout");
    var defaults = main.StyleDefinitionsPart!.Styles!.DocDefaults!;
    var fonts = defaults.RunPropertiesDefault!.RunPropertiesBaseStyle!.RunFonts!;
    var fsz = defaults.RunPropertiesDefault.RunPropertiesBaseStyle.FontSize!;
    var spacing = defaults.ParagraphPropertiesDefault!.ParagraphPropertiesBaseStyle!.SpacingBetweenLines!;
    Check(fonts.Ascii?.Value == MinutesPageLayout.FontName && fsz.Val?.Value == (MinutesPageLayout.BasePt * 2).ToString(),
        $"{what}: default font {MinutesPageLayout.FontName} {MinutesPageLayout.BasePt}pt");
    Check(spacing.After?.Value == "0" && spacing.Before?.Value == "0" && spacing.Line?.Value == "240",
        $"{what}: single spacing, no paragraph gaps");
    var runSizes = main.Document.Body.Descendants<DocumentFormat.OpenXml.Wordprocessing.FontSize>().Select(f => f.Val?.Value).Distinct().ToList();
    Check(runSizes.All(v => v == "22"), $"{what}: every run is 11pt");
}
CheckLayout(tabDocx, "single export");
CheckLayout(docx, "export with signature");
using (var wd = WordprocessingDocument.Open(docx, false))
{
    var ext = wd.MainDocumentPart!.Document.Body!.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().First();
    Check(ext.Cx?.Value == (long)(MinutesPageLayout.SignatureWidthInches * 914400), "signature exported 2in wide (same as page view)");
}
// Header + body + footer appear in export order as consecutive paragraphs (what the page view stacks).
var orderDocx = Path.Combine(work, "order.docx");
DocxExporter.ExportMinutes(orderDocx,
    new() { new() { new RichRun { Text = "HEAD" } } },
    new() { new() { new RichRun { Text = "BODY1" } }, new(), new() { new RichRun { Text = "BODY2" } } },
    new() { new() { new RichRun { Text = "FOOT" } } });
using (var wd = WordprocessingDocument.Open(orderDocx, false))
{
    var paras = wd.MainDocumentPart!.Document.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().Select(p => p.InnerText).ToList();
    Check(string.Join("|", paras) == "HEAD|BODY1||BODY2|FOOT", $"export order header→body→footer, one paragraph per line ({string.Join("|", paras)})");
}
var orderBatchDir = Path.Combine(work, "layoutbatch");
var layoutSummary = DocxExporter.ExportQuarterMinutes(db, q1, orderBatchDir, s.MinutesHeader, s.MinutesFooter, null);
CheckLayout(Directory.GetFiles(layoutSummary.Folder, "*.docx").First(), "batch export");

var tabEvent = meet;
var savedMinutes = db.GetEventMinutes(tabEvent);
db.SaveEventMinutes(tabEvent, tabEnc);
Check(db.GetEventMinutes(tabEvent) == tabEnc, "tabbed minutes saved to database unchanged");
var tabSummary = DocxExporter.ExportQuarterMinutes(db, q1, Path.Combine(work, "tabbatch"), s.MinutesHeader, s.MinutesFooter, null);
var tabFile = Directory.GetFiles(tabSummary.Folder, "*.docx").Select(f =>
{
    using var wd = WordprocessingDocument.Open(f, false);
    return wd.MainDocumentPart!.Document.Body!.Descendants<DocumentFormat.OpenXml.Wordprocessing.TabChar>().Count();
}).Max();
Check(tabFile >= 5, "batch minutes export writes tabs");
db.SaveEventMinutes(tabEvent, savedMinutes);

// delete cascade
db.DeleteMember(m2);
Check(db.GetEventAttendance(call1).Count == 1, "delete member cascades attendance");
db.DeleteEvent(call1);
Check(db.GetEvent(call1) == null, "delete event");

// ---- data folder: pointer file + move/copy ------------------------------------
Console.WriteLine("[Data folder]");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", null);
var defDir = Path.Combine(work, "appdata_default");
AppPaths.DefaultDirOverride = defDir;
Check(AppPaths.DataDir == defDir && AppPaths.ReadPointer() == null, "no pointer -> default folder");
SeedDataFolder(defDir, "Default", "Person");
var custom = Path.Combine(work, "custom data");
AppPaths.ChangeDataDir(custom, DataMoveMode.Copy);
Check(File.Exists(AppPaths.PointerPath), "pointer file written");
Check(AppPaths.DataDir == Path.GetFullPath(custom) && AppPaths.ReadPointer() == Path.GetFullPath(custom), "pointer resolves to custom folder");
Check(File.Exists(Path.Combine(custom, "fire_dept.db")) && File.Exists(Path.Combine(custom, "settings.json")) &&
      File.Exists(Path.Combine(custom, "signature.png")) && File.Exists(Path.Combine(custom, "backups", "old.db")),
    "copy: db, settings, signature and backups copied");
Check(File.Exists(Path.Combine(defDir, "fire_dept.db")) && File.Exists(Path.Combine(defDir, "backups", "old.db")),
    "copy: originals kept");
var moved = Path.Combine(work, "moved");
AppPaths.ChangeDataDir(moved, DataMoveMode.Move);
Check(AppPaths.DataDir == Path.GetFullPath(moved) && DataImport.Inspect(Path.Combine(moved, "fire_dept.db")).Members == 1,
    "move: data readable in new folder");
Check(!File.Exists(Path.Combine(custom, "fire_dept.db")) && !File.Exists(Path.Combine(custom, "settings.json")) &&
      !File.Exists(Path.Combine(custom, "backups", "old.db")), "move: removed from old folder");
var occupied = Path.Combine(work, "occupied");
SeedDataFolder(occupied, "Other", "Dept");
Throws<IOException>(() => AppPaths.ChangeDataDir(occupied, DataMoveMode.Copy), "copy refuses to overwrite existing data");
Check(AppPaths.DataDir == Path.GetFullPath(moved), "failed change leaves folder unchanged");
Check(DataImport.Inspect(Path.Combine(occupied, "fire_dept.db")).Members == 1, "existing data in target untouched");
AppPaths.ChangeDataDir(occupied, DataMoveMode.UseExisting);
Check(AppPaths.DataDir == Path.GetFullPath(occupied), "use existing data in new folder");
AppPaths.ChangeDataDir(null, DataMoveMode.UseExisting);
Check(AppPaths.DataDir == defDir && !File.Exists(AppPaths.PointerPath), "reset to default removes pointer");
Check(AppPaths.ValidateFolder("relative/path") != null, "relative folder rejected");
var aFile = Path.Combine(work, "not_a_folder.txt");
File.WriteAllText(aFile, "x");
Check(AppPaths.ValidateFolder(aFile) != null, "file path rejected as folder");
Throws<IOException>(() => AppPaths.ChangeDataDir(aFile, DataMoveMode.Copy), "change to invalid folder throws");
File.WriteAllText(AppPaths.PointerPath, "{ not json");
Check(AppPaths.DataDir == defDir, "corrupt pointer falls back to default");
File.WriteAllText(AppPaths.PointerPath, "{\"data_dir\": \"" + moved.Replace("\\", "\\\\") + "\"}");
Check(AppPaths.DataDir == moved, "hand-written pointer honoured");
var envDir = Path.Combine(work, "env");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", envDir);
Check(AppPaths.DataDir == envDir && AppPaths.IsEnvOverride, "FIREDEPT_DATA_DIR overrides pointer");
Throws<InvalidOperationException>(() => AppPaths.ChangeDataDir(custom, DataMoveMode.Copy), "env override locks folder setting");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", null);
File.Delete(AppPaths.PointerPath);

// ---- import: validation, preview, backup, replace -----------------------------
Console.WriteLine("[Import]");
Check(!DataImport.Inspect(Path.Combine(work, "nope.db")).IsValid, "missing file invalid");
var zero = Path.Combine(work, "zero.db"); File.WriteAllBytes(zero, Array.Empty<byte>());
Check(!DataImport.Inspect(zero).IsValid, "0-byte file invalid");
var txt = Path.Combine(work, "text.db"); File.WriteAllText(txt, "hello, this is not sqlite at all");
Check(!DataImport.Inspect(txt).IsValid, "non-SQLite file invalid");
var other = Path.Combine(work, "other.db");
RawSql(other, "CREATE TABLE foo (id INTEGER)");
var otherP = DataImport.Inspect(other);
Check(!otherP.IsValid && otherP.Error.Contains("not a Fire Dept"), "SQLite without attendance tables invalid");

// Legacy DB exactly as the first Python version (f15f34e) created it: name-only members,
// no join_date / multiplier / minutes columns. Written in WAL mode with the last rows still
// only in the -wal file (connection kept open) to prove WAL content is imported.
var oldDir = Path.Combine(work, "old_python_app");
Directory.CreateDirectory(oldDir);
var oldDb = Path.Combine(oldDir, "fire_dept.db");
var walConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={oldDb};Pooling=False");
walConn.Open();
ExecOn(walConn, @"
CREATE TABLE members (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, active INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL);
CREATE TABLE quarters (id INTEGER PRIMARY KEY AUTOINCREMENT, year INTEGER NOT NULL, quarter INTEGER NOT NULL, UNIQUE(year, quarter));
CREATE TABLE events (id INTEGER PRIMARY KEY AUTOINCREMENT, quarter_id INTEGER NOT NULL, event_type TEXT NOT NULL, title TEXT,
  location TEXT, call_category TEXT, event_date TEXT NOT NULL, month INTEGER NOT NULL,
  FOREIGN KEY (quarter_id) REFERENCES quarters(id) ON DELETE CASCADE);
CREATE TABLE attendance (id INTEGER PRIMARY KEY AUTOINCREMENT, event_id INTEGER NOT NULL, member_id INTEGER NOT NULL,
  present INTEGER NOT NULL DEFAULT 0, UNIQUE(event_id, member_id));
INSERT INTO members (name, active, created_at) VALUES ('John Smith', 1, '2019-05-01 10:00:00');
INSERT INTO quarters (year, quarter) VALUES (2024, 3);
INSERT INTO events (quarter_id, event_type, title, location, call_category, event_date, month)
  VALUES (1, 'meeting', 'Monthly', 'Station 1', NULL, '2024-07-09', 7);");
ExecOn(walConn, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
ExecOn(walConn, @"
INSERT INTO members (name, active, created_at) VALUES ('Jane Doe', 0, '2020-01-15 09:00:00');
INSERT INTO events (quarter_id, event_type, title, location, call_category, event_date, month)
  VALUES (1, 'call', 'Fire', 'Main St', 'out_of_town', '2024-09-21', 9);
INSERT INTO attendance (event_id, member_id, present) VALUES (1, 1, 1), (2, 1, 1), (2, 2, 1);");
Check(File.Exists(oldDb + "-wal") && new FileInfo(oldDb + "-wal").Length > 0, "legacy db has un-checkpointed -wal data");
File.WriteAllText(Path.Combine(oldDir, "settings.json"),
    "{\"theme\": \"dark\", \"rates\": {\"in_town\": 12.5, \"out_of_town\": 25, \"meetings\": 5}, \"some_python_key\": 1}");
File.WriteAllBytes(Path.Combine(oldDir, "signature.png"), TinyPng());

var pv = DataImport.Inspect(oldDb);
Check(pv.IsValid && pv.Members == 2 && pv.ActiveMembers == 1, $"preview members incl. WAL rows ({pv.Members})");
Check(pv.Events == 2 && pv.Meetings == 1 && pv.Calls == 1 && pv.Quarters == 1 && pv.AttendanceMarks == 3, "preview events/quarters/marks");
Check(pv.FirstEventDate == "2024-07-09" && pv.LastEventDate == "2024-09-21", "preview date range");
Check(pv.Describe().Contains("Members: 2"), "preview description");

var target = Path.Combine(work, "target");
SeedDataFolder(target, "Current", "Member");
var ts = AppSettings.Load(target);
ts.ExportExcelDir = "/reports/here"; ts.LastImportFile = "/somewhere/fire_dept.db"; ts.Save();
var res = DataImport.Import(oldDb, target, includeSideFiles: true);
walConn.Dispose();
Check(res.BackupPath != null && File.Exists(res.BackupPath) && res.BackupPath.Contains(Path.Combine("target", "backups")),
    "current db backed up to backups folder");
Check(res.BackupPath != null && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(res.BackupPath), @"^fire_dept_\d{8}_\d{6}"),
    "backup file is timestamped");
Check(res.BackupPath != null && DataImport.Inspect(res.BackupPath).Members == 1, "backup holds the previous data");
using (var idb = new Database(Path.Combine(target, "fire_dept.db")))
{
    var mem = idb.GetMembers();
    Check(mem.Count == 2, "imported db has both members");
    var john = mem.FirstOrDefault(m => m.LastName == "Smith");
    Check(john != null && john.FirstName == "John" && john.JoinDate == "2019-05-01", "legacy names/join date migrated");
    Check(mem.Any(m => m.LastName == "Doe" && !m.Active && m.InactiveDate.Length > 0), "legacy inactive member migrated");
    var evs = idb.GetAllEvents();
    Check(evs.Count == 2 && evs.All(e => e.CallMultiplier == 1), "legacy events get multiplier column");
    var fireId = evs.First(e => e.EventType == "call").Id;
    Check(idb.CountEventAttendees(fireId) == 2, "attendance imported");
}
var ts2 = AppSettings.Load(target);
Check(ts2.Theme == "dark" && ts2.RateInTown == 12.5, "settings.json imported from source folder");
Check(ts2.ExportExcelDir == "/reports/here" && ts2.LastImportFile == "/somewhere/fire_dept.db", "folder preferences kept on import");
Check(File.ReadAllText(Path.Combine(target, "settings.json")).Contains("some_python_key"), "unknown settings keys kept");
Check(File.Exists(Path.Combine(target, "signature.png")), "signature imported");
using (var chk = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={oldDb};Mode=ReadOnly;Pooling=False"))
{
    chk.Open();
    using var c = chk.CreateCommand();
    c.CommandText = "SELECT COUNT(*) FROM pragma_table_info('members') WHERE name = 'first_name'";
    Check(Convert.ToInt64(c.ExecuteScalar()) == 0, "source database left unmodified");
}
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
Throws<InvalidDataException>(() => DataImport.Import(txt, target, false), "import rejects invalid file");
Check(DataImport.Inspect(Path.Combine(target, "fire_dept.db")).Members == 2, "failed import leaves data intact");

var rres = DataImport.RestoreBackup(res.BackupPath!, target);
Check(rres.Imported.Members == 1 && rres.Imported.Events == 0, "restore previous backup");
Check(DataImport.ListBackups(target).Count(b => Path.GetFileName(b).Contains("_before_")) == 2, "restore backs up current data first");

// ---- migration-before-create fix ------------------------------------------------
Console.WriteLine("[Startup migration]");
var fresh = Path.Combine(work, "fresh_data");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", fresh);
using (new Database(AppPaths.DbPath)) { }  // the empty DB a previous app start left behind
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
var emptyCand = Path.Combine(work, "empty_candidate");
using (new Database(Path.Combine(emptyCand, "fire_dept.db"))) { }
Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
var mig = AppPaths.MigrateLegacyData(emptyCand, oldDir);
Check(mig.Count > 0 && AppPaths.LastMigrationSource == oldDb, "empty candidate skipped, real data found");
Check(DataImport.Inspect(AppPaths.DbPath).Members == 2, "existing EMPTY db replaced by legacy data");
var mig2 = AppPaths.MigrateLegacyData(oldDir);
Check(mig2.Count == 0 && AppPaths.LastMigrationSource == null, "db with data is never overwritten by migration");
Check(AppPaths.LegacyCandidateDirs(Path.Combine(work, "app", "current")).Contains(Path.Combine(work, "app")),
    "candidate dirs include exe parent");

// ---- settings: folder preferences -------------------------------------------------
Console.WriteLine("[Folder settings]");
var ps = AppSettings.Load(fresh);
ps.ExportExcelDir = work; ps.ExportMinutesDir = "/does/not/exist"; ps.SkipImportPrompt = true; ps.Save();
var ps2 = AppSettings.Load(fresh);
Check(ps2.ExportExcelDir == work && ps2.SkipImportPrompt, "folder preferences round-trip");
Check(AppSettings.ResolveDir(ps2.ExportExcelDir) == work, "existing export folder used");
Check(AppSettings.ResolveDir(ps2.ExportMinutesDir) != "/does/not/exist", "missing export folder falls back");
ps2.ResetToDefaults();
Check(ps2.ExportExcelDir == work, "reset to defaults keeps folder preferences");
Environment.SetEnvironmentVariable("FIREDEPT_DATA_DIR", data);
AppPaths.DefaultDirOverride = null;

// ---- full backups & recovery --------------------------------------------------------
Console.WriteLine("[Backups]");
{
    var sqlClear = () => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    var bdata = Path.Combine(work, "bk_data");
    Directory.CreateDirectory(bdata);
    var bdb = Path.Combine(bdata, "fire_dept.db");
    long annId;
    using (var d = new Database(bdb)) { annId = d.AddMember("Ann", "Alpha"); d.AddMember("Bob", "Beta"); }
    sqlClear();
    File.WriteAllText(Path.Combine(bdata, "settings.json"),
        "{\"theme\":\"dark\",\"minutes\":{\"signature\":\"signature.png\"},\"paths\":{\"export_excel_dir\":\"/orig\"}}");
    File.WriteAllBytes(Path.Combine(bdata, "signature.png"), TinyPng());
    var legacyPath = DataImport.BackupCurrent(bdata, "before_import")!; // an old-style database-only backup

    var clock = new DateTime(2026, 3, 10, 15, 0, 0, DateTimeKind.Utc);
    var bs = new BackupService(bdata, "", "9.9.9") { UtcNow = () => clock };
    var defaultsOk = new AppSettings();
    Check(defaultsOk.BackupEnabled && defaultsOk.BackupInterval == "daily" && defaultsOk.BackupRetentionDays == 30,
        "automatic backups on by default (daily, 30 days)");

    // create + verify
    var r1 = bs.Create(BackupType.Manual);
    Check(r1.Success && !r1.Skipped && File.Exists(r1.Path), "manual backup created");
    Check(Path.GetFileName(r1.Path!).StartsWith("FireDeptBackup_") && r1.Path!.EndsWith("_Manual.zip") &&
          AppPaths.SamePath(Path.GetDirectoryName(r1.Path)!, Path.Combine(bdata, "backups")), "backup named + in default folder");
    Check(BackupService.VerifyZip(r1.Path!) == null, "backup verifies");
    Check(!Directory.GetFiles(Path.Combine(bdata, "backups"), "*.partial").Any(), "no temp files left behind");
    using (var z = System.IO.Compression.ZipFile.OpenRead(r1.Path!))
    {
        var names = z.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
        Check(names.SequenceEqual(new[] { "fire_dept.db", "manifest.json", "settings.json", "signature.png" }),
            "zip holds db, settings, signature, manifest");
        var man = BackupService.ReadManifest(r1.Path!)!;
        Check(man["format"]!.GetValue<int>() == 1 && man["type"]!.GetValue<string>() == "Manual" &&
              man["app_version"]!.GetValue<string>() == "9.9.9" && man["created_utc"] != null, "manifest metadata");
        var allMatch = true;
        foreach (var en in man["entries"]!.AsArray())
        {
            var ze = z.GetEntry(en!["name"]!.GetValue<string>())!;
            using var st = ze.Open();
            var h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(st)).ToLowerInvariant();
            allMatch &= h == en["sha256"]!.GetValue<string>() && ze.Length == en["size"]!.GetValue<long>();
        }
        Check(allMatch && man["entries"]!.AsArray().Count == 3, "manifest SHA-256 + size match every entry");
        using var ss = z.GetEntry("signature.png")!.Open();
        using var sigMs = new MemoryStream(); ss.CopyTo(sigMs);
        Check(sigMs.ToArray().SequenceEqual(TinyPng()), "signature bytes stored exactly");
    }
    Check(bs.ListAll().First(e => e.Path == r1.Path).Status == BackupStatus.Verified, "history shows Verified");

    // corruption detection
    var t1 = Path.Combine(work, "tamper1.zip");
    File.Copy(r1.Path!, t1);
    var bytes = File.ReadAllBytes(t1);
    for (var i = bytes.Length / 3; i < bytes.Length / 3 + 64; i++) bytes[i] ^= 0x5A;
    File.WriteAllBytes(t1, bytes);
    Check(BackupService.VerifyZip(t1) != null, "tampered zip bytes detected");
    var t2 = Path.Combine(work, "tamper2.zip");
    File.Copy(r1.Path!, t2);
    using (var z = System.IO.Compression.ZipFile.Open(t2, System.IO.Compression.ZipArchiveMode.Update))
    {
        z.GetEntry("fire_dept.db")!.Delete();
        using var w = z.CreateEntry("fire_dept.db").Open();
        w.Write(System.Text.Encoding.ASCII.GetBytes("not a database at all"));
    }
    Check(BackupService.VerifyZip(t2) is { } e2 && (e2.Contains("checksum") || e2.Contains("size")),
        "replaced database fails hash check");
    var t3 = Path.Combine(work, "tamper3.zip");
    File.Copy(r1.Path!, t3);
    using (var z = System.IO.Compression.ZipFile.Open(t3, System.IO.Compression.ZipArchiveMode.Update))
    {
        byte[] dbBytes;
        using (var s0 = z.GetEntry("fire_dept.db")!.Open()) using (var m0 = new MemoryStream()) { s0.CopyTo(m0); dbBytes = m0.ToArray(); }
        for (var i = 4096; i < Math.Min(dbBytes.Length, 4096 * 3); i++) dbBytes[i] = 0xFF; // trash b-tree pages
        z.GetEntry("fire_dept.db")!.Delete();
        using (var w = z.CreateEntry("fire_dept.db").Open()) w.Write(dbBytes);
        string manText;
        using (var mr = new StreamReader(z.GetEntry("manifest.json")!.Open())) manText = mr.ReadToEnd();
        var man = System.Text.Json.Nodes.JsonNode.Parse(manText)!.AsObject();
        foreach (var en in man["entries"]!.AsArray())
            if (en!["name"]!.GetValue<string>() == "fire_dept.db")
            {
                en["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dbBytes)).ToLowerInvariant();
                en["size"] = dbBytes.LongLength;
            }
        z.GetEntry("manifest.json")!.Delete();
        using var mw = new StreamWriter(z.CreateEntry("manifest.json").Open());
        mw.Write(man.ToJsonString());
    }
    var e3 = BackupService.VerifyZip(t3);
    Check(e3 != null && (e3.Contains("integrity") || e3.Contains("could not be opened") || e3.Contains("missing")),
        $"corrupt database with matching hashes fails integrity check ({e3})");
    Check(!bs.Verify(t1).Success, "Verify() reports a damaged backup as failed (no exception)");

    // skip-if-unchanged + monthly promotion
    clock = clock.AddDays(1);
    var r0 = bs.Create(BackupType.Automatic);
    Check(r0.Success && r0.Skipped, "routine backup skipped when a manual backup already holds the same data");
    using (var d = new Database(bdb)) d.AddMember("Cy", "Charlie");
    sqlClear();
    var ra = bs.Create(BackupType.Automatic);
    Check(ra.Success && !ra.Skipped && ra.Path!.EndsWith("_Monthly.zip"), "first automatic backup of the month is the Monthly recovery point");
    clock = clock.AddDays(1);
    var rb = bs.Create(BackupType.Automatic);
    Check(rb.Success && rb.Skipped, "routine backup skipped when nothing changed");
    Check(bs.LoadState().LastAutoUtc == clock, "skip still counts as up to date for the schedule");
    using (var d = new Database(bdb)) d.AddMember("Cal", "Gamma");
    sqlClear();
    clock = clock.AddHours(1);
    var rc = bs.Create(BackupType.Automatic);
    Check(rc.Success && !rc.Skipped && rc.Path!.EndsWith("_Automatic.zip"), "routine backup made after data changed");
    File.WriteAllText(Path.Combine(bdata, "settings.json"),
        "{\"theme\":\"light\",\"minutes\":{\"signature\":\"signature.png\"},\"paths\":{\"export_excel_dir\":\"/orig\"}}");
    clock = clock.AddDays(1);
    var rd = bs.Create(BackupType.Automatic);
    Check(rd.Success && !rd.Skipped, "settings change also triggers a backup");

    // interval logic
    var now0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    Check(BackupService.IsDue(BackupInterval.Daily, null, now0), "due when never backed up");
    Check(!BackupService.IsDue(BackupInterval.Daily, now0.AddHours(-23), now0) && BackupService.IsDue(BackupInterval.Daily, now0.AddHours(-24), now0),
        "daily interval");
    Check(!BackupService.IsDue(BackupInterval.Every3Days, now0.AddHours(-71), now0) && BackupService.IsDue(BackupInterval.Every3Days, now0.AddDays(-3), now0),
        "every-3-days interval");
    Check(!BackupService.IsDue(BackupInterval.Weekly, now0.AddDays(-6.9), now0) && BackupService.IsDue(BackupInterval.Weekly, now0.AddDays(-7), now0),
        "weekly interval");
    Check(BackupService.ParseInterval("weekly") == BackupInterval.Weekly && BackupService.ParseInterval("every3days") == BackupInterval.Every3Days &&
          BackupService.ParseInterval("junk") == BackupInterval.Daily && BackupService.IntervalKey(BackupInterval.Every3Days) == "every3days",
        "interval parse/keys");
    Check(BackupService.IsOverdue(BackupInterval.Daily, now0.AddDays(-2.5), now0) && !BackupService.IsOverdue(BackupInterval.Daily, now0.AddHours(-30), now0),
        "overdue warning threshold");

    // retention
    var rdir = Path.Combine(work, "retention");
    Directory.CreateDirectory(rdir);
    var rnow = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    string Fake(TimeSpan age, string type)
    {
        var p = Path.Combine(rdir, $"FireDeptBackup_{(rnow - age).ToLocalTime():yyyyMMdd_HHmmss}_{type}.zip");
        File.WriteAllText(p, "x");
        return p;
    }
    var newest = Fake(TimeSpan.FromDays(1), "Automatic");
    var auto29 = Fake(TimeSpan.FromDays(29), "Automatic");
    var auto31 = Fake(TimeSpan.FromDays(31), "Automatic");
    var pre40 = Fake(TimeSpan.FromDays(40), "PreDelete");
    var upd35 = Fake(TimeSpan.FromDays(35), "PreUpdate");
    var mon11 = Fake(TimeSpan.FromDays(335), "Monthly");
    var mon13 = Fake(TimeSpan.FromDays(400), "Monthly");
    var man400 = Fake(TimeSpan.FromDays(400), "Manual");
    var leg = Path.Combine(rdir, "fire_dept_20200101_000000_before_import.db"); File.WriteAllText(leg, "x");
    File.SetLastWriteTimeUtc(leg, rnow.AddDays(-900));
    var unknown = Path.Combine(rdir, "FireDeptBackup_mine.zip"); File.WriteAllText(unknown, "x");
    var otherZip = Path.Combine(rdir, "something_else.zip"); File.WriteAllText(otherZip, "x");
    var rs = new BackupService(bdata, rdir, "t") { UtcNow = () => rnow };
    var del = rs.ApplyRetention(rdir);
    Check(!File.Exists(auto31) && !File.Exists(pre40) && !File.Exists(upd35), "automatic/protective backups older than 30 days deleted");
    Check(File.Exists(auto29) && File.Exists(newest), "backups within 30 days kept");
    Check(File.Exists(mon11) && !File.Exists(mon13), "monthly points kept 12 months, then deleted");
    Check(File.Exists(man400) && File.Exists(leg), "manual and legacy backups never deleted");
    Check(File.Exists(unknown) && File.Exists(otherZip) && del.Count == 4, "unrecognised files never deleted");
    var rdir2 = Path.Combine(work, "retention2"); Directory.CreateDirectory(rdir2);
    var only = Path.Combine(rdir2, $"FireDeptBackup_{rnow.AddDays(-90).ToLocalTime():yyyyMMdd_HHmmss}_Automatic.zip"); File.WriteAllText(only, "x");
    new BackupService(bdata, rdir2, "t") { UtcNow = () => rnow, RetentionDays = 30 }.ApplyRetention(rdir2);
    Check(File.Exists(only), "the newest backup is always kept");

    // legacy .db backups
    var legEntry = bs.ListAll().FirstOrDefault(e => e.Path == Path.GetFullPath(legacyPath));
    Check(legEntry != null && legEntry.Type == BackupType.Legacy && legEntry.Status == BackupStatus.Legacy &&
          legEntry.TypeText == "Legacy (database only)", "legacy .db backup listed as Legacy");
    Check(bs.Verify(legacyPath).Success && bs.ListAll().First(e => e.Path == Path.GetFullPath(legacyPath)).StatusText == "Legacy (verified)",
        "legacy backup verifies");
    var badLeg = Path.Combine(bdata, "backups", "fire_dept_20200101_000000_broken.db"); File.WriteAllText(badLeg, "garbage");
    Check(!bs.Verify(badLeg).Success, "broken legacy file fails verification");
    var sigBefore = File.ReadAllBytes(Path.Combine(bdata, "signature.png"));
    clock = clock.AddDays(1);
    var lr = bs.Restore(legacyPath);
    Check(lr.Success && DataImport.Inspect(bdb).Members == 2, "legacy restore (database only)");
    Check(lr.RecoveryPointPath != null && lr.RecoveryPointPath.EndsWith("_PreRestore.zip") && BackupService.VerifyZip(lr.RecoveryPointPath) == null,
        "restore creates a verified Pre-Restore recovery point");
    Check(File.ReadAllText(Path.Combine(bdata, "settings.json")).Contains("light") &&
          File.ReadAllBytes(Path.Combine(bdata, "signature.png")).SequenceEqual(sigBefore), "legacy restore leaves settings/signature alone");
    Check(!bs.Restore(badLeg).Success, "invalid legacy file is refused before anything changes");
    Check(DataImport.Inspect(bdb).Members == 2, "data intact after refused restore");

    // full restore round trip
    using (var d = new Database(bdb)) { d.AddMember("Dee", "Delta"); d.AddMember("Eve", "Echo"); }
    sqlClear();
    File.WriteAllText(Path.Combine(bdata, "settings.json"),
        "{\"theme\":\"light\",\"minutes\":{\"signature\":\"signature.jpg\"},\"paths\":{\"export_excel_dir\":\"/keep\"},\"backup\":{\"interval\":\"weekly\"}}");
    File.Delete(Path.Combine(bdata, "signature.png"));
    File.WriteAllBytes(Path.Combine(bdata, "signature.jpg"), new byte[] { 1, 2, 3, 4 });
    clock = clock.AddDays(1);
    var rr = bs.Restore(r1.Path!);
    var restoredSettings = AppSettings.Load(bdata);
    Check(rr.Success && DataImport.Inspect(bdb).Members == 2, "zip restore brings back the database");
    Check(restoredSettings.Theme == "dark" && restoredSettings.Signature == "signature.png", "zip restore brings back settings");
    Check(restoredSettings.ExportExcelDir == "/keep" && restoredSettings.BackupInterval == "weekly",
        "restore keeps this computer's folder + backup settings");
    Check(File.Exists(Path.Combine(bdata, "signature.png")) && File.ReadAllBytes(Path.Combine(bdata, "signature.png")).SequenceEqual(TinyPng()) &&
          !File.Exists(Path.Combine(bdata, "signature.jpg")), "zip restore brings back the signature image");
    Check(!Directory.GetFiles(bdata, "*.before-restore*").Any() && !Directory.GetDirectories(bdata, ".restore_*").Any(),
        "no leftovers after a successful restore");
    using (var z = System.IO.Compression.ZipFile.OpenRead(rr.RecoveryPointPath!))
        Check(z.GetEntry("signature.jpg") != null, "recovery point captured the replaced data");
    Check(DataImport.ListBackups(bdata).Count >= 1, "legacy backup APIs still work alongside zips");

    // rollback on simulated failure
    using (var d = new Database(bdb)) d.AddMember("Fay", "Foxtrot");
    sqlClear();
    File.WriteAllText(Path.Combine(bdata, "settings.json"), "{\"theme\":\"light\",\"minutes\":{\"signature\":\"signature.png\"}}");
    var dbBefore = File.ReadAllBytes(bdb);
    var setBefore = File.ReadAllText(Path.Combine(bdata, "settings.json"));
    bs.RestoreSwapHook = p => { if (p.EndsWith("settings.json")) throw new IOException("simulated disk failure"); };
    clock = clock.AddDays(1);
    var rf = bs.Restore(rd.Path!);
    bs.RestoreSwapHook = null;
    Check(!rf.Success && rf.RolledBack && rf.RecoveryPointPath != null && rf.Message.Contains(rf.RecoveryPointPath),
        "failed restore rolls back and names the recovery point");
    Check(File.ReadAllBytes(bdb).SequenceEqual(dbBefore) && File.ReadAllText(Path.Combine(bdata, "settings.json")) == setBefore &&
          DataImport.Inspect(bdb).Members == 3, "original files intact after rollback");
    Check(!Directory.GetFiles(bdata, "*.before-restore*").Any(), "rollback leaves no .before-restore files");

    // unavailable destination
    var fileDest = Path.Combine(work, "i_am_a_file"); File.WriteAllText(fileDest, "x");
    BackupResult? fr = null;
    try { fr = new BackupService(bdata, fileDest, "t").Create(BackupType.Manual); } catch (Exception) { fr = null; }
    Check(fr is { Success: true, UsedFallback: true } && fr.FallbackReason != null &&
          AppPaths.SamePath(Path.GetDirectoryName(fr.Path!)!, Path.Combine(bdata, "backups")), "unavailable destination falls back to default folder");
    var badData = Path.Combine(work, "bad_data"); Directory.CreateDirectory(badData);
    using (new Database(Path.Combine(badData, "fire_dept.db"))) { }
    sqlClear();
    File.WriteAllText(Path.Combine(badData, "backups"), "a file where the folder should be");
    BackupResult? br = null; var threw = false;
    try { br = new BackupService(badData, fileDest, "t").Create(BackupType.Manual); } catch (Exception) { threw = true; }
    Check(!threw && br is { Success: false } && !string.IsNullOrEmpty(br.Error), "no usable destination → error result, not exception");
    Check(BackupState.Load(badData).LastError != null, "failure recorded in backup state");
    var noDb = Path.Combine(work, "no_db"); Directory.CreateDirectory(noDb);
    Check(new BackupService(noDb, "", "t").Create(BackupType.Automatic) is { Success: false }, "missing database → error result");

    // protective-backup throttling
    var pdata = Path.Combine(work, "prot_data"); Directory.CreateDirectory(pdata);
    using (var d = new Database(Path.Combine(pdata, "fire_dept.db"))) d.AddMember("Gus", "Golf");
    sqlClear();
    var pclock = new DateTime(2026, 4, 2, 10, 0, 0, DateTimeKind.Utc);
    var ps3 = new BackupService(pdata, "", "t") { UtcNow = () => pclock };
    var p1 = ps3.Create(BackupType.PreDelete);
    pclock = pclock.AddMinutes(1);
    var p2 = ps3.Create(BackupType.PreDelete);
    Check(p1.Success && !p1.Skipped && p2.Success && p2.Skipped, "repeat Pre-Delete within minutes on unchanged data is skipped");
    pclock = pclock.AddMinutes(10);
    var p3 = ps3.Create(BackupType.PreDelete);
    Check(p3.Success && !p3.Skipped, "Pre-Delete made again after the throttle window");
    using (var d = new Database(Path.Combine(pdata, "fire_dept.db"))) d.AddMember("Hal", "Hotel");
    sqlClear();
    pclock = pclock.AddMinutes(1);
    var p4 = ps3.Create(BackupType.PreDelete);
    Check(p4.Success && !p4.Skipped, "Pre-Delete not skipped when data changed");
    pclock = pclock.AddSeconds(30);
    var p5 = ps3.Create(BackupType.PreUpdate);
    Check(p5.Success && !p5.Skipped, "Pre-Update backups are never throttled");

    // settings round trip
    var bset = AppSettings.Load(pdata);
    bset.BackupEnabled = false; bset.BackupInterval = "every3days"; bset.BackupRetentionDays = 45; bset.BackupDestination = work; bset.Save();
    var bset2 = AppSettings.Load(pdata);
    Check(!bset2.BackupEnabled && bset2.BackupInterval == "every3days" && bset2.BackupRetentionDays == 45 && bset2.BackupDestination == work,
        "backup settings round-trip");
    bset2.ResetToDefaults();
    Check(bset2.BackupDestination == work && bset2.BackupInterval == "every3days", "reset to defaults keeps backup settings");
}

Console.WriteLine($"\n{passed} passed, {failures} failed. Outputs in {work}");
return failures == 0 ? 0 : 1;

static void SeedDataFolder(string dir, string first, string last)
{
    Directory.CreateDirectory(Path.Combine(dir, "backups"));
    using (var d = new Database(Path.Combine(dir, "fire_dept.db"))) d.AddMember(first, last);
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"theme\": \"light\"}");
    File.WriteAllBytes(Path.Combine(dir, "signature.png"), TinyPng());
    File.WriteAllText(Path.Combine(dir, "backups", "old.db"), "backup");
}

static void ExecOn(Microsoft.Data.Sqlite.SqliteConnection c, string sql)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}

static void RawSql(string path, string sql)
{
    using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
    {
        c.Open();
        ExecOn(c, sql);
    }
}

static byte[] TinyPng() => Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8z8DAwMDAxMDAwMDAAAANHQEDasKb6QAAAABJRU5ErkJggg==");

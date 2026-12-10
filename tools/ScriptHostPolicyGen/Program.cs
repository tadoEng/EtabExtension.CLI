// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

// Reads ETABSv1.dll as metadata only; never starts or attaches to ETABS.
string Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault()
    ?? throw new ArgumentException("missing " + name);

switch (args.FirstOrDefault())
{
    case "manifest":
        File.WriteAllBytes(Arg("--out"), PolicyGenerator.GenerateDeniedManifest(Arg("--dll")));
        Console.WriteLine("wrote " + Arg("--out"));
        return 0;
    case "members":
        File.WriteAllBytes(Arg("--out"), PolicyGenerator.GenerateMemberPolicy(Arg("--dll")));
        Console.WriteLine("wrote " + Arg("--out"));
        return 0;
    case "families":
        {
            var (unmapped, extra) = PolicyGenerator.CheckFamilies(Arg("--dll"));
            Console.WriteLine($"unmapped interfaces: {unmapped.Count} {string.Join(", ", unmapped)}");
            Console.WriteLine($"table rows naming no interface: {extra.Count} {string.Join(", ", extra)}");
            return unmapped.Count + extra.Count == 0 ? 0 : 1;
        }
    case "check-policy":
        {
            var problems = PolicyGenerator.CheckMemberPolicy(Arg("--dll"), MemberPolicy.Committed);
            foreach (var p in problems) Console.WriteLine(p);
            Console.WriteLine($"rows {MemberPolicy.Committed.RowCount}, problems {problems.Count}");
            return problems.Count == 0 ? 0 : 1;
        }
    case "propose":
        {
            var names = File.ReadAllLines(Arg("--members")).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
            var proposals = PolicyGenerator.Propose(Arg("--dll"), names, Arg("--cardex"));
            File.WriteAllText(Arg("--out"), JsonSerializer.Serialize(proposals, Json.Pretty) + "\n");
            Console.WriteLine($"proposed {proposals.Count} rows, flagged {proposals.Count(p => p.Flags.Count > 0)}: wrote {Arg("--out")}");
            return 0;
        }
    default:
        Console.Error.WriteLine("usage: manifest --dll <ETABSv1.dll> --out <file> | families --dll <dll> | check-policy --dll <dll> | propose --dll <dll> --members <file> --cardex <pages.jsonl> --out <file>");
        return 64;
}

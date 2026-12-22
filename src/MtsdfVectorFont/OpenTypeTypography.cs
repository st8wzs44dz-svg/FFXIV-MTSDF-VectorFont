using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FfxivMtsdfShared;

internal readonly record struct FdtKernEntry(uint RawCp1, uint RawCp2, ushort Sjis1, ushort Sjis2, int RightOff);

/// <summary>
/// Font-agnostic OpenType SFNT parser:
///   1) Extracts genuine kerning pairs from OpenType GPOS (PairPos Format 1/2 + Extension Type 9)
///      with automatic fallback to legacy TrueType `kern` Format 0.
///   2) Finds the optimal Latin emSize minimizing FDT integer-advance quantization error
///      (e.g., 50.0pt for GoogleSans 1000upem -> 0.000px digit rounding error).
///   3) Rebuilds sorted FFXIV `.fdt` `knhd` kerning tables compatible with `0x64f150` 64-bit binary search.
/// </summary>
internal static class OpenTypeTypography
{
    private sealed class SfntFont
    {
        public required byte[] Data;
        public required Dictionary<string, (int Off, int Len)> Tables;
        public ushort UnitsPerEm;
        public Dictionary<int, ushort> CpToGid = new();
    }

    private static ushort ReadU16(byte[] d, int o) => (ushort)((d[o] << 8) | d[o + 1]);
    private static short  ReadI16(byte[] d, int o) => (short)((d[o] << 8) | d[o + 1]);
    private static uint   ReadU32(byte[] d, int o) => ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3];

    private static SfntFont? LoadFont(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            byte[] d = File.ReadAllBytes(path);
            if (d.Length < 12) return null;

            int sfntOff = 0;
            if (d[0] == 't' && d[1] == 't' && d[2] == 'c' && d[3] == 'f')
            {
                if (d.Length < 16 || ReadU32(d, 8) == 0) return null;
                uint rawOff = ReadU32(d, 12);
                if (rawOff > (uint)(d.Length - 12)) return null;
                sfntOff = (int)rawOff;
            }
            if (sfntOff < 0 || sfntOff + 12 > d.Length) return null;

            ushort numTables = ReadU16(d, sfntOff + 4);
            if ((long)sfntOff + 12 + (long)numTables * 16 > d.Length) return null;

            var tables = new Dictionary<string, (int Off, int Len)>(numTables, StringComparer.Ordinal);
            for (int i = 0; i < numTables; i++)
            {
                int r = sfntOff + 12 + i * 16;
                string tag = Encoding.ASCII.GetString(d, r, 4);
                uint uOff = ReadU32(d, r + 8);
                uint uLen = ReadU32(d, r + 12);
                if ((ulong)uOff + uLen <= (ulong)d.Length)
                    tables[tag] = ((int)uOff, (int)uLen);
            }
            if (!tables.TryGetValue("head", out var head) || head.Len < 20) return null;
            ushort upem = ReadU16(d, head.Off + 18);
            if (upem == 0) return null;

            var sfnt = new SfntFont { Data = d, Tables = tables, UnitsPerEm = upem };
            if (tables.TryGetValue("cmap", out var cmap))
                sfnt.CpToGid = ParseCmap(d, cmap.Off);
            return sfnt;
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<int, ushort> ParseCmap(byte[] d, int cmapOff)
    {
        var map = new Dictionary<int, ushort>();
        if (cmapOff < 0 || cmapOff + 4 > d.Length) return map;
        ushort nSub = ReadU16(d, cmapOff + 2);
        int fmt12Off = -1, fmt4Off = -1;
        for (int i = 0; i < nSub; i++)
        {
            int r = cmapOff + 4 + i * 8;
            if (r + 8 > d.Length) break;
            uint subRel = ReadU32(d, r + 4);
            if ((ulong)cmapOff + subRel + 2 > (ulong)d.Length) continue;
            int subOff = cmapOff + (int)subRel;
            ushort fmt = ReadU16(d, subOff);
            if (fmt == 12 && fmt12Off < 0) fmt12Off = subOff;
            else if (fmt == 4 && fmt4Off < 0) fmt4Off = subOff;
        }

        if (fmt12Off >= 0 && fmt12Off + 16 <= d.Length)
        {
            uint ng = ReadU32(d, fmt12Off + 12);
            for (uint i = 0; i < ng; i++)
            {
                ulong ru = (ulong)fmt12Off + 16 + (ulong)i * 12;
                if (ru + 12 > (ulong)d.Length) break;
                int r = (int)ru;
                uint sc = ReadU32(d, r), ec = ReadU32(d, r + 4), sg = ReadU32(d, r + 8);
                uint end = Math.Min(ec, 0x10FFFFu);
                if (sc > end || end - sc > 0x20000u) continue;
                for (uint cp = sc; cp <= end; cp++)
                {
                    uint gidVal = sg + (cp - sc);
                    if (gidVal <= 0xFFFF)
                        map[(int)cp] = (ushort)gidVal;
                }
            }
            return map;
        }

        if (fmt4Off >= 0 && fmt4Off + 16 <= d.Length)
        {
            int segCnt = ReadU16(d, fmt4Off + 6) / 2;
            int endArr = fmt4Off + 14;
            int startArr = endArr + segCnt * 2 + 2;
            int idDeltaArr = startArr + segCnt * 2;
            int idRangeArr = idDeltaArr + segCnt * 2;
            for (int i = 0; i < segCnt; i++)
            {
                int ec = ReadU16(d, endArr + i * 2);
                int sc = ReadU16(d, startArr + i * 2);
                if (sc == 0xFFFF && ec == 0xFFFF) break;
                short delta = ReadI16(d, idDeltaArr + i * 2);
                int rangeOff = ReadU16(d, idRangeArr + i * 2);
                for (int cp = sc; cp <= ec; cp++)
                {
                    ushort gid;
                    if (rangeOff == 0)
                        gid = (ushort)((cp + delta) & 0xFFFF);
                    else
                    {
                        int gOff = idRangeArr + i * 2 + rangeOff + (cp - sc) * 2;
                        if (gOff + 2 > d.Length) continue;
                        gid = ReadU16(d, gOff);
                        if (gid != 0) gid = (ushort)((gid + delta) & 0xFFFF);
                    }
                    if (gid != 0) map[cp] = gid;
                }
            }
        }
        return map;
    }

    /// <summary>
    /// Searches [targetEm - 1.4, targetEm + 1.4] in 0.1pt steps (within [cjkSize*0.90, cjkSize*1.18])
    /// to pick the Latin emSize that minimizes integer advance rounding errors in FFXIV FDTs.
    /// </summary>
    public static double OptimizeAdvanceSize(string fontPath, double targetEm, double cjkSize)
    {
        if (!double.IsFinite(cjkSize) || cjkSize <= 0) cjkSize = 48.0;
        if (!double.IsFinite(targetEm) || targetEm <= 0) targetEm = cjkSize;
        var font = LoadFont(fontPath);
        if (font == null || !font.Tables.TryGetValue("hhea", out var hhea) || hhea.Len < 36 || !font.Tables.TryGetValue("hmtx", out var hmtx))
            return Math.Round(targetEm, 1);

        int numHmtx = ReadU16(font.Data, hhea.Off + 34);
        if (numHmtx == 0) return Math.Round(targetEm, 1);

        var samples = new List<(ushort Adv, double Weight)>();
        for (int cp = 0x21; cp <= 0x7E; cp++)
        {
            if (!font.CpToGid.TryGetValue(cp, out ushort gid) || gid == 0) continue;
            int idx = Math.Min((int)gid, numHmtx - 1);
            int off = hmtx.Off + idx * 4;
            if (off + 2 > font.Data.Length) continue;
            ushort adv = ReadU16(font.Data, off);
            double w = (cp is >= '0' and <= '9') ? 4.0 : (cp is >= 'A' and <= 'Z' or >= 'a' and <= 'z') ? 1.5 : 0.8;
            samples.Add((adv, w));
        }
        if (samples.Count == 0) return Math.Round(targetEm, 1);

        double lo = Math.Max(cjkSize * 0.90, targetEm - 1.4);
        double hi = Math.Min(cjkSize * 1.18, targetEm + 1.4);
        double bestSz = Math.Round(targetEm, 1);
        double bestScore = double.MaxValue;

        for (double sz = Math.Round(lo, 1); sz <= hi + 0.001; sz = Math.Round(sz + 0.1, 1))
        {
            double errSum = 0.0, wSum = 0.0;
            foreach (var (adv, w) in samples)
            {
                double exact = (double)adv / font.UnitsPerEm * sz;
                double diff = Math.Abs(exact - Math.Round(exact));
                errSum += diff * diff * w; // penalize large worst-case jumps more heavily
                wSum += w;
            }
            // Mild preference for staying close to optical target size so height doesn't drift noticeably
            double distPenalty = Math.Abs(sz - targetEm) * 0.012;
            double score = errSum / Math.Max(1.0, wSum) + distPenalty;
            if (score < bestScore)
            {
                bestScore = score;
                bestSz = sz;
            }
        }
        return bestSz;
    }

    public static List<FdtKernEntry> ExtractKerningPairs(
        string fontPath,
        IReadOnlyDictionary<int, (uint RawCp, ushort Sjis)> availableGlyphs,
        double emSize)
    {
        var result = new List<FdtKernEntry>();
        var font = LoadFont(fontPath);
        if (font == null || availableGlyphs.Count == 0) return result;

        var gidToCps = new Dictionary<ushort, List<int>>();
        foreach (int cp in availableGlyphs.Keys)
        {
            if (font.CpToGid.TryGetValue(cp, out ushort gid) && gid != 0)
            {
                if (!gidToCps.TryGetValue(gid, out var list))
                {
                    list = new List<int>(1);
                    gidToCps[gid] = list;
                }
                list.Add(cp);
            }
        }
        if (gidToCps.Count == 0) return result;

        var pairUnits = new Dictionary<(ushort G1, ushort G2), int>();
        if (font.Tables.TryGetValue("GPOS", out var gpos))
            ExtractGposPairPos(font.Data, gpos.Off, gidToCps, pairUnits);

        if (pairUnits.Count == 0 && font.Tables.TryGetValue("kern", out var kern))
            ExtractLegacyKern(font.Data, kern.Off, gidToCps, pairUnits);

        var dedup = new Dictionary<(uint R1, uint R2), FdtKernEntry>();
        foreach (var ((g1, g2), units) in pairUnits)
        {
            int px = (int)Math.Round((double)units / font.UnitsPerEm * emSize);
            if (px == 0) continue;
            if (!gidToCps.TryGetValue(g1, out var cps1) || !gidToCps.TryGetValue(g2, out var cps2)) continue;
            foreach (int cp1 in cps1)
            {
                var (r1, s1) = availableGlyphs[cp1];
                foreach (int cp2 in cps2)
                {
                    var (r2, s2) = availableGlyphs[cp2];
                    dedup[(r1, r2)] = new FdtKernEntry(r1, r2, s1, s2, px);
                }
            }
        }

        result.AddRange(dedup.Values);
        return result;
    }

    private static void ExtractGposPairPos(
        byte[] d, int gposOff,
        Dictionary<ushort, List<int>> gidToCps,
        Dictionary<(ushort G1, ushort G2), int> pairUnits)
    {
        if (gposOff + 10 > d.Length) return;
        int scrOff  = gposOff + ReadU16(d, gposOff + 4);
        int featOff = gposOff + ReadU16(d, gposOff + 6);
        int lookOff = gposOff + ReadU16(d, gposOff + 8);

        var chosenFeats = new HashSet<ushort>();
        if (scrOff + 2 <= d.Length)
        {
            ushort scrCnt = ReadU16(d, scrOff);
            for (int i = 0; i < scrCnt; i++)
            {
                int sr = scrOff + 2 + i * 6;
                if (sr + 6 > d.Length) break;
                string tag = Encoding.ASCII.GetString(d, sr, 4);
                if (tag is not ("DFLT" or "latn" or "hani" or "kana")) continue;
                int scriptPos = scrOff + ReadU16(d, sr + 4);
                if (scriptPos + 4 > d.Length) continue;
                ushort dfltLs = ReadU16(d, scriptPos);
                if (dfltLs != 0)
                    CollectLangSysFeatures(d, scriptPos + dfltLs, chosenFeats);

                ushort lsCnt = ReadU16(d, scriptPos + 2);
                for (int k = 0; k < lsCnt; k++)
                {
                    int lr = scriptPos + 4 + k * 6;
                    if (lr + 6 > d.Length) break;
                    string lsTag = Encoding.ASCII.GetString(d, lr, 4);
                    ushort lsOff = ReadU16(d, lr + 4);
                    if (lsOff == 0) continue;
                    if (dfltLs == 0 || lsTag is "ZHS " or "CHN " or "JAN " or "ZHT ")
                        CollectLangSysFeatures(d, scriptPos + lsOff, chosenFeats);
                }
            }
        }

        var kernLookups = new List<ushort>();
        var seenLookup = new HashSet<ushort>();
        if (featOff + 2 <= d.Length)
        {
            ushort featCnt = ReadU16(d, featOff);
            foreach (ushort fi in chosenFeats.OrderBy(x => x))
            {
                if (fi >= featCnt) continue;
                int fr = featOff + 2 + fi * 6;
                if (fr + 6 > d.Length) continue;
                if (Encoding.ASCII.GetString(d, fr, 4) != "kern") continue;
                int fPos = featOff + ReadU16(d, fr + 4);
                if (fPos + 4 > d.Length) continue;
                ushort lCnt = ReadU16(d, fPos + 2);
                for (int j = 0; j < lCnt && fPos + 4 + j * 2 + 2 <= d.Length; j++)
                {
                    ushort li = ReadU16(d, fPos + 4 + j * 2);
                    if (seenLookup.Add(li)) kernLookups.Add(li);
                }
            }
        }

        if (lookOff + 2 > d.Length) return;
        ushort totalLookups = ReadU16(d, lookOff);
        if (kernLookups.Count == 0 && featOff + 2 <= d.Length)
        {
            // Targeted fallback: collect only features explicitly tagged "kern" across any LangSys
            ushort featCnt = ReadU16(d, featOff);
            for (ushort fi = 0; fi < featCnt; fi++)
            {
                int fr = featOff + 2 + fi * 6;
                if (fr + 6 > d.Length) break;
                if (Encoding.ASCII.GetString(d, fr, 4) != "kern") continue;
                int fPos = featOff + ReadU16(d, fr + 4);
                if (fPos + 4 > d.Length) continue;
                ushort lCnt = ReadU16(d, fPos + 2);
                for (int j = 0; j < lCnt && fPos + 4 + j * 2 + 2 <= d.Length; j++)
                {
                    ushort li = ReadU16(d, fPos + 4 + j * 2);
                    if (seenLookup.Add(li)) kernLookups.Add(li);
                }
            }
        }
        if (kernLookups.Count == 0) return;

        foreach (ushort li in kernLookups)
        {
            if (li >= totalLookups) continue;
            int lo = lookOff + ReadU16(d, lookOff + 2 + li * 2);
            if (lo + 6 > d.Length) continue;
            ushort lType = ReadU16(d, lo);
            ushort subCnt = ReadU16(d, lo + 4);
            var lookupMatched = new HashSet<(ushort, ushort)>();

            for (int si = 0; si < subCnt && lo + 6 + si * 2 + 2 <= d.Length; si++)
            {
                int so = lo + ReadU16(d, lo + 6 + si * 2);
                if (so + 4 > d.Length) continue;
                ushort actualType = lType;
                if (lType == 9)
                {
                    if (so + 8 > d.Length) continue;
                    actualType = ReadU16(d, so + 2);
                    so += (int)ReadU32(d, so + 4);
                }
                if (actualType != 2 || so + 10 > d.Length) continue;

                ushort pFmt = ReadU16(d, so);
                if (pFmt == 1)
                {
                    ushort covOff = ReadU16(d, so + 2), vf1 = ReadU16(d, so + 4), vf2 = ReadU16(d, so + 6), psCnt = ReadU16(d, so + 8);
                    int v1Sz = ValueRecordSize(vf1), v2Sz = ValueRecordSize(vf2);
                    int recSz = 2 + v1Sz + v2Sz;
                    var cov = ReadCoverage(d, so + covOff);
                    foreach (var (g1, idx) in cov)
                    {
                        if (!gidToCps.ContainsKey(g1) || idx >= psCnt) continue;
                        int psOff = so + ReadU16(d, so + 10 + idx * 2);
                        if (psOff + 2 > d.Length) continue;
                        ushort pvCnt = ReadU16(d, psOff);
                        for (int pi = 0; pi < pvCnt; pi++)
                        {
                            int ro = psOff + 2 + pi * recSz;
                            if (ro + recSz > d.Length) break;
                            ushort g2 = ReadU16(d, ro);
                            if (!gidToCps.ContainsKey(g2)) continue;
                            int xAdv = ReadPairKernUnits(d, ro + 2, vf1, v1Sz, vf2);
                            if (lookupMatched.Add((g1, g2)) && xAdv != 0)
                                pairUnits[(g1, g2)] = pairUnits.GetValueOrDefault((g1, g2)) + xAdv;
                        }
                    }
                }
                else if (pFmt == 2 && so + 16 <= d.Length)
                {
                    ushort covOff = ReadU16(d, so + 2), vf1 = ReadU16(d, so + 4), vf2 = ReadU16(d, so + 6);
                    ushort cd1Off = ReadU16(d, so + 8), cd2Off = ReadU16(d, so + 10);
                    ushort c1Cnt = ReadU16(d, so + 12), c2Cnt = ReadU16(d, so + 14);
                    int v1Sz = ValueRecordSize(vf1), v2Sz = ValueRecordSize(vf2);
                    int c2Sz = v1Sz + v2Sz;
                    if (c2Sz == 0) continue;

                    var cov = ReadCoverage(d, so + covOff);
                    var cls1 = ReadClassDef(d, so + cd1Off);
                    var cls2 = ReadClassDef(d, so + cd2Off);

                    var activeG1 = new List<(ushort Gid, ushort Cls)>();
                    foreach (ushort g1 in cov.Keys)
                        if (gidToCps.ContainsKey(g1))
                        {
                            ushort c1 = cls1.GetValueOrDefault(g1);
                            if (c1 < c1Cnt) activeG1.Add((g1, c1));
                        }
                    var activeG2 = new List<(ushort Gid, ushort Cls)>();
                    foreach (ushort g2 in gidToCps.Keys)
                    {
                        ushort c2 = cls2.GetValueOrDefault(g2);
                        if (c2 < c2Cnt) activeG2.Add((g2, c2));
                    }

                    foreach (var (g1, c1) in activeG1)
                    {
                        int rowBase = so + 16 + c1 * c2Cnt * c2Sz;
                        foreach (var (g2, c2) in activeG2)
                        {
                            if (!lookupMatched.Add((g1, g2))) continue;
                            int recOff = rowBase + c2 * c2Sz;
                            if (recOff + c2Sz > d.Length) continue;
                            int xAdv = ReadPairKernUnits(d, recOff, vf1, v1Sz, vf2);
                            if (xAdv != 0)
                                pairUnits[(g1, g2)] = pairUnits.GetValueOrDefault((g1, g2)) + xAdv;
                        }
                    }
                }
            }
        }
    }

    private static void ExtractLegacyKern(
        byte[] d, int kernOff,
        Dictionary<ushort, List<int>> gidToCps,
        Dictionary<(ushort G1, ushort G2), int> pairUnits)
    {
        if (kernOff + 4 > d.Length) return;
        ushort version = ReadU16(d, kernOff);
        if (version != 0) return;
        ushort nTables = ReadU16(d, kernOff + 2);
        int pos = kernOff + 4;
        for (int ti = 0; ti < nTables; ti++)
        {
            if (pos + 6 > d.Length) break;
            ushort subLen = ReadU16(d, pos + 2);
            ushort cov = ReadU16(d, pos + 4);
            int fmt = (cov >> 8) & 0xFF;
            if (fmt == 0 && (cov & 0x01) != 0 && (cov & 0x02) == 0 && pos + 14 <= d.Length)
            {
                ushort nPairs = ReadU16(d, pos + 6);
                int pOff = pos + 14;
                for (int pi = 0; pi < nPairs && pOff + 6 <= d.Length; pi++, pOff += 6)
                {
                    ushort g1 = ReadU16(d, pOff), g2 = ReadU16(d, pOff + 2);
                    short val = ReadI16(d, pOff + 4);
                    if (val != 0 && gidToCps.ContainsKey(g1) && gidToCps.ContainsKey(g2))
                        pairUnits[(g1, g2)] = pairUnits.GetValueOrDefault((g1, g2)) + val;
                }
            }
            if (subLen == 0) break;
            pos += subLen;
        }
    }

    private static Dictionary<ushort, int> ReadCoverage(byte[] d, int off)
    {
        var map = new Dictionary<ushort, int>();
        if (off + 4 > d.Length) return map;
        ushort fmt = ReadU16(d, off), cnt = ReadU16(d, off + 2);
        if (fmt == 1)
        {
            for (int i = 0; i < cnt && off + 4 + i * 2 + 2 <= d.Length; i++)
                map[ReadU16(d, off + 4 + i * 2)] = i;
        }
        else if (fmt == 2)
        {
            for (int i = 0; i < cnt && off + 4 + i * 6 + 6 <= d.Length; i++)
            {
                ushort sg = ReadU16(d, off + 4 + i * 6), eg = ReadU16(d, off + 6 + i * 6), sci = ReadU16(d, off + 8 + i * 6);
                for (int g = sg; g <= eg; g++) map[(ushort)g] = sci + (g - sg);
            }
        }
        return map;
    }

    private static Dictionary<ushort, ushort> ReadClassDef(byte[] d, int off)
    {
        var map = new Dictionary<ushort, ushort>();
        if (off + 4 > d.Length) return map;
        ushort fmt = ReadU16(d, off);
        if (fmt == 1 && off + 6 <= d.Length)
        {
            ushort sg = ReadU16(d, off + 2), gc = ReadU16(d, off + 4);
            for (int i = 0; i < gc && off + 6 + i * 2 + 2 <= d.Length; i++)
                map[(ushort)(sg + i)] = ReadU16(d, off + 6 + i * 2);
        }
        else if (fmt == 2)
        {
            ushort rc = ReadU16(d, off + 2);
            for (int i = 0; i < rc && off + 4 + i * 6 + 6 <= d.Length; i++)
            {
                ushort sg = ReadU16(d, off + 4 + i * 6), eg = ReadU16(d, off + 6 + i * 6), cv = ReadU16(d, off + 8 + i * 6);
                for (int g = sg; g <= eg; g++) map[(ushort)g] = cv;
            }
        }
        return map;
    }

    private static void CollectLangSysFeatures(byte[] d, int lsPos, HashSet<ushort> chosenFeats)
    {
        if (lsPos + 6 > d.Length) return;
        ushort req = ReadU16(d, lsPos + 2);
        ushort fCnt = ReadU16(d, lsPos + 4);
        if (req != 0xFFFF) chosenFeats.Add(req);
        for (int j = 0; j < fCnt && lsPos + 6 + j * 2 + 2 <= d.Length; j++)
            chosenFeats.Add(ReadU16(d, lsPos + 6 + j * 2));
    }

    private static int ValueRecordSize(ushort vf)
    {
        int cnt = 0;
        for (int b = 0; b < 8; b++) if ((vf & (1 << b)) != 0) cnt += 2;
        return cnt;
    }

    private static int ReadValueRecordXPlacement(byte[] d, int off, ushort vf)
    {
        if ((vf & 1) != 0 && off + 2 <= d.Length) return ReadI16(d, off);
        return 0;
    }

    private static int ReadValueRecordXAdvance(byte[] d, int off, ushort vf)
    {
        int pos = off;
        if ((vf & 1) != 0) pos += 2; // xPlacement
        if ((vf & 2) != 0) pos += 2; // yPlacement
        if ((vf & 4) != 0 && pos + 2 <= d.Length) return ReadI16(d, pos);
        return 0;
    }

    private static int ReadPairKernUnits(byte[] d, int recOff, ushort vf1, int v1Sz, ushort vf2)
    {
        int adj = ReadValueRecordXAdvance(d, recOff, vf1);
        if (vf2 != 0 && recOff + v1Sz < d.Length)
        {
            int adv2 = ReadValueRecordXAdvance(d, recOff + v1Sz, vf2);
            int xpl2 = ReadValueRecordXPlacement(d, recOff + v1Sz, vf2);
            adj += adv2 != 0 ? adv2 : xpl2;
        }
        return adj;
    }

    /// <summary>
    /// Rewrites an `.fdt` file with a newly sorted `knhd` table.
    /// FFXIV (`0x64f150`) binary-searches `knhd` entries sorted ascending by `((ulong)RawCp1 << 32) | RawCp2`.
    /// </summary>
    public static byte[] WithSortedKerning(byte[] fdt, int ftOff, int gcnt, IReadOnlyList<FdtKernEntry> kerns)
    {
        var sorted = kerns
            .GroupBy(k => (k.RawCp1, k.RawCp2))
            .Select(g => g.Last())
            .Where(k => k.RightOff != 0)
            .OrderBy(k => ((ulong)k.RawCp1 << 32) | k.RawCp2)
            .ToArray();

        int ktOff = ftOff + 32 + gcnt * 16;
        byte[] outFdt = new byte[ktOff + 16 + sorted.Length * 16];
        Buffer.BlockCopy(fdt, 0, outFdt, 0, Math.Min(fdt.Length, ktOff));
        BitConverter.TryWriteBytes(outFdt.AsSpan(12), ktOff);
        BitConverter.TryWriteBytes(outFdt.AsSpan(ftOff + 8), sorted.Length);
        Encoding.ASCII.GetBytes("knhd").CopyTo(outFdt, ktOff);
        BitConverter.TryWriteBytes(outFdt.AsSpan(ktOff + 4), sorted.Length);
        BitConverter.TryWriteBytes(outFdt.AsSpan(ktOff + 8), 0);
        BitConverter.TryWriteBytes(outFdt.AsSpan(ktOff + 12), 0);

        for (int i = 0; i < sorted.Length; i++)
        {
            int ko = ktOff + 16 + i * 16;
            BitConverter.TryWriteBytes(outFdt.AsSpan(ko + 0), sorted[i].RawCp1);
            BitConverter.TryWriteBytes(outFdt.AsSpan(ko + 4), sorted[i].RawCp2);
            BitConverter.TryWriteBytes(outFdt.AsSpan(ko + 8), sorted[i].Sjis1);
            BitConverter.TryWriteBytes(outFdt.AsSpan(ko + 10), sorted[i].Sjis2);
            BitConverter.TryWriteBytes(outFdt.AsSpan(ko + 12), sorted[i].RightOff);
        }
        return outFdt;
    }
}

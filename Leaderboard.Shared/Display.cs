using System;
using System.Collections.Generic;
using System.Globalization;

namespace LapCatCounter.Leaderboard;

public static class LeaderboardDisplay
{
    public static string Summary(long seconds,long sessions)
        => Duration(seconds)+", across "+Part(Math.Max(0,sessions),"session");

    public static string Duration(long seconds)
    {
        var time=TimeSpan.FromSeconds(Math.Max(0,seconds));
        var parts=new List<string>();
        if(time.Days>0) parts.Add(Part(time.Days,"day"));
        if(time.Hours>0) parts.Add(Part(time.Hours,"hour"));
        if(time.Minutes>0) parts.Add(Part(time.Minutes,"minute"));
        return parts.Count>0?string.Join(", ",parts):"less than 1 minute";
    }
    private static string Part(long value,string unit)=>value.ToString("N0",CultureInfo.InvariantCulture)+" "+unit+(value==1?"":"s");
}

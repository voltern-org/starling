// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Intrinsics.Temporal;

/// <summary>The chinese and dangi lunisolar calendars. The year is the
/// related ISO year: the ISO year in which the lunar year starts. A leap year
/// has 13 months; its leap month <c>MxxL</c> follows month <c>Mxx</c>.
/// Years 1900 to 2102 come from ICU4X's published tables; other years use
/// ICU4X's mean new moon and mean solar term rule, which needs no astronomy
/// and covers the whole Temporal date range.</summary>
internal sealed class ChineseCalendar : CalendarSystem
{
    private const long MsPerDay = 86_400_000;

    // A mean Gregorian year (146097 / 400 days) and a twelfth of it.
    private const long MeanYearMs = 31_556_952_000;
    private const long MeanSolarTermMs = 2_629_746_000;

    // The mean synodic month of 29.530588853 days, truncated to milliseconds.
    private const long MeanSynodicMonthMs = 2_551_442_876;
    private const double MeanSynodicMonthDays = 29.530588853;

    private const long UtcPlus8Ms = 8 * 3_600_000;
    private const long UtcPlus9Ms = 9 * 3_600_000;

    // Local mean time of Beijing, UTC+1397/180 hours, which China used before 1912.
    private const long BeijingMeanTimeMs = 27_940_000;

    private const int FirstQingYear = 1900;
    private const int FirstModernYear = 1912;

    // The December 1999 solstice at 07:44 UTC and the January 2000 new moon at 18:14 UTC.
    private static readonly long s_solsticeMs = (TemporalMath.IsoDateToEpochDays(1999, 12, 22) * MsPerDay) + (((7 * 60) + 44) * 60_000);
    private static readonly long s_newMoonMs = (TemporalMath.IsoDateToEpochDays(2000, 1, 6) * MsPerDay) + (((18 * 60) + 14) * 60_000);

    // Each row is "<ISO date of the new year> <ordinal of the leap month, 0 for
    // none> <month lengths, L for 30 days and S for 29>". From ICU4X
    // components/calendar/src/cal/east_asian_traditional/{qing,china,korea}_data.rs
    // at commit d8653c20a1d4: © 2020-2024 Unicode, Inc. Unicode License v3;
    // see THIRD_PARTY_NOTICES.md.
    private static readonly LunarYear[] s_qing = Parse(
    [
        "1900-01-31 9 SLSSLSLLSLLSL",
        "1901-02-19 0 SLSSLSLSLLLS",
        "1902-02-08 0 LSLSSLSLSLLL",
        "1903-01-29 6 SLSLSSLSSLLSL",
        "1904-02-16 0 LLSLSSLSSLLS",
        "1905-02-04 0 LLSLLSSLSLSL",
        "1906-01-25 5 SLLSLSLSLSLSL",
        "1907-02-13 0 SLSLSLLSLSLS",
        "1908-02-02 0 LSSLLSLSLLSL",
        "1909-01-22 3 SLSSLSLSLLLSL",
        "1910-02-10 0 SLSSLSLSLLLS",
        "1911-01-30 7 LSLSSLSSLLSLL",
    ]);

    private static readonly LunarYear[] s_china = Parse(
    [
        "1912-02-18 0 LSLSSLSSLLSL",
        "1913-02-06 0 LLSLSSLSSLSL",
        "1914-01-26 6 LLSLSLSLSSLSL",
        "1915-02-14 0 LSLLSLSLSLSS",
        "1916-02-03 0 LLSLSLLSLSLS",
        "1917-01-23 3 LSSLSLLSLLSLS",
        "1918-02-11 0 LSSLSLSLLSLL",
        "1919-02-01 8 SLSSLSSLLSLLL",
        "1920-02-20 0 SLSSLSSLSLLL",
        "1921-02-08 0 LSLSSLSSLSLL",
        "1922-01-28 6 LSLLSSLSSLSLL",
        "1923-02-16 0 SLLSLSLSSLSL",
        "1924-02-05 0 SLLSLLSLSLSS",
        "1925-01-24 5 LSLSLLSLLSLSL",
        "1926-02-13 0 SSLSLSLLSLLS",
        "1927-02-02 0 LSSLSLSLSLLL",
        "1928-01-23 3 SLSSLSSLSLLLL",
        "1929-02-10 0 SLSSLSSLSLLL",
        "1930-01-30 7 SLLSSLSSLSLLS",
        "1931-02-17 0 LLSLSLSSLSLS",
        "1932-02-06 0 LLLSLSLSSLSL",
        "1933-01-26 6 SLLSLLSLSLSSL",
        "1934-02-14 0 SLSLLSLSLLSL",
        "1935-02-04 0 SSLSLSLLSLLS",
        "1936-01-24 4 LSSLSSLLSLLLS",
        "1937-02-11 0 LSSLSSLSLLLS",
        "1938-01-31 8 LLSSLSSLSLLSL",
        "1939-02-19 0 LLSSLSSLSLSL",
        "1940-02-08 0 LLSLSLSSLSLS",
        "1941-01-27 7 LLSLLSLSSLSLS",
        "1942-02-15 0 LSLLSLSLSLSL",
        "1943-02-05 0 SLSLSLLSLSLS",
        "1944-01-25 5 LSLSLSLSLLSLL",
        "1945-02-13 0 SSLSSLSLLLSL",
        "1946-02-02 0 LSSLSSLSLLSL",
        "1947-01-22 3 LLSSLSSLSLSLL",
        "1948-02-10 0 LSLSLSSLSLSL",
        "1949-01-29 8 LSLLSLSSLSLSL",
        "1950-02-17 0 SLLSLLSSLSLS",
        "1951-02-06 0 LSLLSLSLSLSL",
        "1952-01-27 6 SLSLSLSLLSLSL",
        "1953-02-14 0 SLSSLLSLLSLS",
        "1954-02-03 0 LSLSSLSLLSLL",
        "1955-01-24 4 SLSLSSLSLSLLL",
        "1956-02-12 0 SLSLSSLSLSLL",
        "1957-01-31 9 LSLSLSSLSLSLS",
        "1958-02-18 0 LLLSLSSLSLSL",
        "1959-02-08 0 SLLSLSLSLSLS",
        "1960-01-28 7 LSLSLLSLSLSLS",
        "1961-02-15 0 LSLSLSLLSLSL",
        "1962-02-05 0 SLSSLSLLSLLS",
        "1963-01-25 5 LSLSSLSLSLLLS",
        "1964-02-13 0 LSLSSLSLSLLL",
        "1965-02-02 0 SLSLSSLSSLLS",
        "1966-01-21 4 LLLSLSSLSSLLS",
        "1967-02-09 0 LLSLLSSLSLSL",
        "1968-01-30 8 SLSLLSLSLSLSL",
        "1969-02-17 0 SLSLSLLSLSLS",
        "1970-02-06 0 LSSLSLLSLLSL",
        "1971-01-27 6 SLSSLSLSLLLSL",
        "1972-02-15 0 SLSSLSLSLLSL",
        "1973-02-03 0 LSLSSLSSLLSL",
        "1974-01-23 5 LLSLSSLSSLLSL",
        "1975-02-11 0 LLSLSSLSSLSL",
        "1976-01-31 9 LLSLSLSLSSLSL",
        "1977-02-18 0 LSLLSLSLSLSS",
        "1978-02-07 0 LSLLSLLSLSLS",
        "1979-01-28 7 LSSLSLLSLLSLS",
        "1980-02-16 0 LSSLSLSLLSLL",
        "1981-02-05 0 SLSSLSSLLSLL",
        "1982-01-25 5 LSLSSLSSLSLLL",
        "1983-02-13 0 LSLSSLSSLSLL",
        "1984-02-02 11 LSLLSSLSSLSLL",
        "1985-02-20 0 SLLSLSLSSLSL",
        "1986-02-09 0 SLLSLLSLSLSS",
        "1987-01-29 7 LSLSLLSLLSLSS",
        "1988-02-17 0 LSLSLSLLSLLS",
        "1989-02-06 0 LSSLSLSLSLLL",
        "1990-01-27 6 SLSSLSSLSLLLL",
        "1991-02-15 0 SLSSLSSLSLLL",
        "1992-02-04 0 SLLSSLSSLSLL",
        "1993-01-23 4 SLLSLSLSSLSLS",
        "1994-02-10 0 LLLSLSLSSLSL",
        "1995-01-31 9 SLLSLSLLSSLSL",
        "1996-02-19 0 SLSLLSLSLLSS",
        "1997-02-07 0 LSLSLSLLSLLS",
        "1998-01-28 6 LSSLSSLLSLLSL",
        "1999-02-16 0 LSSLSSLSLLLS",
        "2000-02-05 0 LLSSLSSLSLLS",
        "2001-01-24 5 LLSLSLSSLSLSL",
        "2002-02-12 0 LLSLSLSSLSLS",
        "2003-02-01 0 LLSLLSLSSLSL",
        "2004-01-22 3 SLSLLSLSLSLSL",
        "2005-02-09 0 SLSLSLLSLSLS",
        "2006-01-29 8 LSLSLSLSLLSLL",
        "2007-02-18 0 SSLSSLSLLLSL",
        "2008-02-07 0 LSSLSSLSLLSL",
        "2009-01-26 6 LLSSLSSLSLSLL",
        "2010-02-14 0 LSLSLSSLSLSL",
        "2011-02-03 0 LSLLSLSSLSLS",
        "2012-01-23 5 LSLLSLSLSLSLS",
        "2013-02-10 0 LSLSLLSLSLSL",
        "2014-01-31 10 SLSLSLSLLSLSL",
        "2015-02-19 0 SLSSLSLLLSLS",
        "2016-02-08 0 LSLSSLSLLSLL",
        "2017-01-28 7 SLSLSSLSLSLLL",
        "2018-02-16 0 SLSLSSLSLSLL",
        "2019-02-05 0 LSLSLSSLSSLL",
        "2020-01-25 5 SLLLSLSSLSLSL",
        "2021-02-12 0 SLLSLSLSLSLS",
        "2022-02-01 0 LSLSLLSLSLSL",
        "2023-01-22 3 SLSSLLSLLSLSL",
        "2024-02-10 0 SLSSLSLLSLLS",
        "2025-01-29 7 LSLSSLSLSLLLS",
        "2026-02-17 0 LSLSSLSSLLLS",
        "2027-02-06 0 LLSLSSLSSLLS",
        "2028-01-26 6 LLLSLSSLSSLLS",
        "2029-02-13 0 LLSLSLSLSSLL",
        "2030-02-03 0 SLSLLSLSLSLS",
        "2031-01-23 4 SLLSLSLLSLSLS",
        "2032-02-11 0 LSSLSLLSLLSL",
        "2033-01-31 12 SLSSLSLSLLLSL",
        "2034-02-19 0 SLSSLSLSLLSL",
        "2035-02-08 0 LSLSSLSSLLSL",
        "2036-01-28 7 LLSLSSLSSLSLL",
        "2037-02-15 0 LLSLSSLSSLSL",
        "2038-02-04 0 LLSLSLSLSSLS",
        "2039-01-24 6 LLSLLSLSLSLSS",
        "2040-02-12 0 LSLLSLSLLSLS",
        "2041-02-01 0 SLSLSLLSLLSL",
        "2042-01-22 3 SLSSLSLSLLSLL",
        "2043-02-10 0 SLSSLSSLLSLL",
        "2044-01-30 8 LSLSSLSSLSLLL",
        "2045-02-17 0 LSLSSLSSLSLL",
        "2046-02-06 0 LSLSLSLSSLSL",
        "2047-01-26 6 LSLLSLSLSSLSL",
        "2048-02-14 0 SLLSLLSLSSLS",
        "2049-02-02 0 LSLSLLSLLSLS",
        "2050-01-23 4 SLSLSLSLLSLLS",
        "2051-02-11 0 LSSLSSLLSLLL",
        "2052-02-01 9 SLSSLSSLSLLLL",
        "2053-02-19 0 SLSSLSSLSLLL",
        "2054-02-08 0 SLLSSLSSLSLL",
        "2055-01-28 7 SLLSLSLSSLSLS",
        "2056-02-15 0 LLLSLSLSSLSL",
        "2057-02-04 0 SLLSLSLSLSLS",
        "2058-01-24 5 LSLSLSLLSLLSS",
        "2059-02-12 0 LSLSLSLSLLLS",
        "2060-02-02 0 LSSLSSLSLLLS",
        "2061-01-21 4 LLSSLSSLSLLLS",
        "2062-02-09 0 LLSSLSSLSLLS",
        "2063-01-29 8 LLSLSLSSLSLSL",
        "2064-02-17 0 LLSLSLSSLSLS",
        "2065-02-05 0 LLSLLSLSSLSL",
        "2066-01-26 6 SLSLLSLSLSLSL",
        "2067-02-14 0 SLSLSLLSLSLS",
        "2068-02-03 0 LSLSSLLSLLSL",
        "2069-01-23 5 SLSLSSLSLLLSL",
        "2070-02-11 0 SLSLSSLSLLSL",
        "2071-01-31 9 LSLSLSSLSLSLL",
        "2072-02-19 0 LSLSLSSLSLSL",
        "2073-02-07 0 LSLLSLSSLSLS",
        "2074-01-27 7 LSLLSLSLSLSLS",
        "2075-02-15 0 LSLSLLSLSLSL",
        "2076-02-05 0 SLSLSLSLLSLS",
        "2077-01-24 5 LSLSSLSLLLSLS",
        "2078-02-12 0 LSLSSLSLLSLL",
        "2079-02-02 0 SLSLSSLSLSLL",
        "2080-01-22 4 LSLSLSSLSSLLL",
        "2081-02-09 0 SLLSLSSLSSLL",
        "2082-01-29 8 SLLLSSLSLSSLL",
        "2083-02-17 0 SLLSLSLSLSLS",
        "2084-02-06 0 LSLSLLSLSLSL",
        "2085-01-26 6 SLSSLLSLLSLSL",
        "2086-02-14 0 SLSSLSLLSLLS",
        "2087-02-03 0 LSLSSLSLSLLL",
        "2088-01-24 5 SLSLSSLSSLLLS",
        "2089-02-10 0 LLSLSSSLSLLS",
        "2090-01-30 9 LLLSLSSLSSLLS",
        "2091-02-18 0 LLSLSLSLSSLS",
        "2092-02-07 0 LLSLLSLSLSLS",
        "2093-01-27 7 SLLSLSLLSLSLS",
        "2094-02-15 0 SLSLSLLSLLSL",
        "2095-02-05 0 SLSSLSLSLLLS",
        "2096-01-25 5 LSLSSLSSLLLSL",
        "2097-02-12 0 LSLSSSLSLLSL",
        "2098-02-01 0 LLSLSSSLSLSL",
        "2099-01-21 3 LLSLLSSLSSLSL",
        "2100-02-09 0 LLSLSLSLSSLS",
        "2101-01-29 8 LLSLLSLSLSSLS",
        "2102-02-17 0 LSLLSLSLLSLS",
    ]);

    private static readonly LunarYear[] s_korea = Parse(
    [
        "1912-02-18 0 LSLSSLSSLLSL",
        "1913-02-06 0 LLSLSSLSSLSL",
        "1914-01-26 6 LLSLLSSLSLSSL",
        "1915-02-14 0 LSLLSLSLSLSL",
        "1916-02-04 0 SLSLSLLSLSLS",
        "1917-01-23 3 LSSLSLLSLLSLS",
        "1918-02-11 0 LSSLSLSLLLSL",
        "1919-02-01 8 SLSSLSLSLLSLL",
        "1920-02-20 0 SLSSLSSLLSLL",
        "1921-02-08 0 LSLSSLSSLSLL",
        "1922-01-28 6 LSLLSSLSSLSLL",
        "1923-02-16 0 SLLSLSLSLSSL",
        "1924-02-05 0 LSLSLLSLSLSS",
        "1925-01-24 5 LSLLSLSLLSLSL",
        "1926-02-13 0 SSLSLSLLSLLS",
        "1927-02-02 0 LSSLSLSLLSLL",
        "1928-01-23 3 SLSSLSSLLSLLL",
        "1929-02-10 0 SLSSLSSLSLLL",
        "1930-01-30 7 SLLSSLSSLSLLS",
        "1931-02-17 0 LLLSSLSSLSLS",
        "1932-02-06 0 LLLSLSLSSLSL",
        "1933-01-26 6 SLLSLLSLSLSSL",
        "1934-02-14 0 SLSLLSLLSLSL",
        "1935-02-04 0 SSLSLSLLSLLS",
        "1936-01-24 4 LSSLSLSLSLLLS",
        "1937-02-11 0 LSSLSSLSLLLS",
        "1938-01-31 8 LLSSLSSLSLLSL",
        "1939-02-19 0 LLSSLSSLSLSL",
        "1940-02-08 0 LLSLSLSSLSLS",
        "1941-01-27 7 LLSLLSLSSLSLS",
        "1942-02-15 0 LSLLSLLSLSSL",
        "1943-02-05 0 SLSLSLLSLLSL",
        "1944-01-26 5 SSLSLSLSLLSLL",
        "1945-02-13 0 SSLSSLSLLLSL",
        "1946-02-02 0 LSSLSSLSLLSL",
        "1947-01-22 3 LLSSLSSLSLSLL",
        "1948-02-10 0 LSLSLSSLSLSL",
        "1949-01-29 8 LLSLSLSSLSLSL",
        "1950-02-17 0 LSLLSLSSLSLS",
        "1951-02-06 0 LSLLSLSLSLSL",
        "1952-01-27 6 SLSLSLLSLSLSL",
        "1953-02-14 0 SLSSLLSLLSLL",
        "1954-02-04 0 SSLSSLSLLSLL",
        "1955-01-24 4 LSSLSSLSLSLLL",
        "1956-02-12 0 SLSLSSLSLSLL",
        "1957-01-31 9 LSLSLSSLSLSLL",
        "1958-02-19 0 SLLSLSSLSLSL",
        "1959-02-08 0 SLLSLSLSLSLS",
        "1960-01-28 7 LSLSLLSLSLSLS",
        "1961-02-15 0 LSLSLSLLSLSL",
        "1962-02-05 0 SLSSLSLLSLLS",
        "1963-01-25 5 LSLSSLSLSLLLS",
        "1964-02-13 0 LSLSSLSLSLLL",
        "1965-02-02 0 SLSLSSLSSLLL",
        "1966-01-22 4 SLLSLSSLSSLLS",
        "1967-02-09 0 LLSLLSSLSLSL",
        "1968-01-30 8 SLLSLSLSLSLSL",
        "1969-02-17 0 SLSLSLLSLSLS",
        "1970-02-06 0 LSSLLSLSLLSL",
        "1971-01-27 6 SLSSLSLSLLLSL",
        "1972-02-15 0 SLSSLSLSLLLS",
        "1973-02-03 0 LSLSSLSSLLLS",
        "1974-01-23 5 LLSLSSLSSLLSL",
        "1975-02-11 0 LLSLSSLSSLSL",
        "1976-01-31 9 LLSLSLSLSLSSL",
        "1977-02-18 0 LSLLSLSLSLSS",
        "1978-02-07 0 LLSLSLLSLSLS",
        "1979-01-28 7 LSSLSLLSLLSLS",
        "1980-02-16 0 LSSLSLSLLSLL",
        "1981-02-05 0 SLSSLSSLLSLL",
        "1982-01-25 5 LSLSSLSSLLSLL",
        "1983-02-13 0 LSLSSLSSLSLL",
        "1984-02-02 11 LSLLSSLSSLSLL",
        "1985-02-20 0 SLLSLSLSSLSL",
        "1986-02-09 0 SLLSLLSLSLSS",
        "1987-01-29 7 LSLLSLSLLSLSL",
        "1988-02-18 0 SSLSLSLLSLLS",
        "1989-02-06 0 LSSLSLSLLSLL",
        "1990-01-27 6 SLSSLSSLLSLLL",
        "1991-02-15 0 SLSSLSSLSLLL",
        "1992-02-04 0 SLLSSLSSLSLL",
        "1993-01-23 4 SLLSLSLSSLSLS",
        "1994-02-10 0 LLLSLSLSSLSL",
        "1995-01-31 9 SLLSLLSLSLSSL",
        "1996-02-19 0 SLSLLSLSLLSL",
        "1997-02-08 0 SSLSLSLLSLLS",
        "1998-01-28 6 LSSLSSLLSLLLS",
        "1999-02-16 0 LSSLSSLSLLLS",
        "2000-02-05 0 LLSSLSSLSLLS",
        "2001-01-24 5 LLLSSLSSLSLSL",
        "2002-02-12 0 LLSLSLSSLSLS",
        "2003-02-01 0 LLSLLSLSSLSL",
        "2004-01-22 3 SLSLLSLSLSLSL",
        "2005-02-09 0 SLSLSLLSLLSS",
        "2006-01-29 8 LSLSLSLSLLSLL",
        "2007-02-18 0 SSLSSLSLLLSL",
        "2008-02-07 0 LSSLSSLSLLSL",
        "2009-01-26 6 LLSSLSSLSLSLL",
        "2010-02-14 0 LSLSLSSLSLSL",
        "2011-02-03 0 LSLLSLSSLSLS",
        "2012-01-23 4 LSLLLSLSSLSLS",
        "2013-02-10 0 LSLLSLSLSLSL",
        "2014-01-31 10 SLSLSLSLLSLSL",
        "2015-02-19 0 SLSSLSLLLSLS",
        "2016-02-08 0 LSLSSLSLLSLL",
        "2017-01-28 6 SLSLSSLSLSLLL",
        "2018-02-16 0 SLSLSSLSLSLL",
        "2019-02-05 0 LSLSLSSLSLSL",
        "2020-01-25 5 LSLLSLSSLSLSL",
        "2021-02-12 0 SLLSLSLSLSLS",
        "2022-02-01 0 LSLSLLSLSLSL",
        "2023-01-22 3 SLSLSLSLLSLSL",
        "2024-02-10 0 SLSSLSLLSLLS",
        "2025-01-29 7 LSLSSLSLSLLLS",
        "2026-02-17 0 LSLSSLSLSLLL",
        "2027-02-07 0 SLSLSSLSSLLL",
        "2028-01-27 6 SLLSLSSLSSLLS",
        "2029-02-13 0 LLSLLSSLSSLL",
        "2030-02-03 0 SLSLLSLSLSLS",
        "2031-01-23 4 LSLSLSLLSLSLS",
        "2032-02-11 0 LSSLSLLSLLSL",
        "2033-01-31 12 SLSSLSLSLLLSL",
        "2034-02-19 0 SLSSLSLSLLLS",
        "2035-02-08 0 LSLSSLSSLLSL",
        "2036-01-28 7 LLSLSSLSSLLSL",
        "2037-02-15 0 LLSLSSLSSLSL",
        "2038-02-04 0 LLSLSLSLSSLS",
        "2039-01-24 6 LLSLLSLSLSLSS",
        "2040-02-12 0 LSLLSLLSLSLS",
        "2041-02-01 0 LSSLSLLSLLSL",
        "2042-01-22 3 SLSSLSLSLLSLL",
        "2043-02-10 0 SLSSLSSLLSLL",
        "2044-01-30 8 LSLSSLSSLSLLL",
        "2045-02-17 0 LSLSSLSSLSLL",
        "2046-02-06 0 LSLLSSLSSLSL",
        "2047-01-26 6 LSLLSLSLSSLSL",
        "2048-02-14 0 SLLSLLSLSLSS",
        "2049-02-02 0 LSLSLLSLLSLS",
        "2050-01-23 4 LSSLSLSLLSLLS",
        "2051-02-11 0 LSSLSLSLSLLL",
        "2052-02-01 9 SLSSLSSLLSLLL",
        "2053-02-19 0 SLSSLSSLSLLL",
        "2054-02-08 0 SLLSSLSSLSLL",
        "2055-01-28 7 SLLSLSLSSLSLS",
        "2056-02-15 0 LLLSLSLSSLSL",
        "2057-02-04 0 SLLSLSLLSSLS",
        "2058-01-24 5 LSLSLLSLSLLSS",
        "2059-02-12 0 LSLSLSLLSLLS",
        "2060-02-02 0 LSSLSSLLSLLL",
        "2061-01-22 4 SLSSLSSLSLLLS",
        "2062-02-09 0 LLSSLSSLSLLS",
        "2063-01-29 8 LLSLSLSSLSLSL",
        "2064-02-17 0 LLSLSLSSLSLS",
        "2065-02-05 0 LLSLLSLSSLSL",
        "2066-01-26 6 SLSLLSLSLSLSL",
        "2067-02-14 0 SLSLSLLSLSLS",
        "2068-02-03 0 LSLSLSLSLLSL",
        "2069-01-23 5 LSSLSSLSLLLSL",
        "2070-02-11 0 LSSLSSLSLLSL",
        "2071-01-31 9 LLSSLSSLSLSLL",
        "2072-02-19 0 LSLSLSSLSLSL",
        "2073-02-07 0 LSLLSLSSLSLS",
        "2074-01-27 7 LSLLSLSLSLSLS",
        "2075-02-15 0 LSLSLLSLSLSL",
        "2076-02-05 0 SLSLSLSLLSLS",
        "2077-01-24 5 LSLSSLSLLLSLS",
        "2078-02-12 0 LSLSSLSLLSLL",
        "2079-02-02 0 SLSLSSLSLSLL",
        "2080-01-22 4 LSLSLSSLSLSLL",
        "2081-02-09 0 LSLSLSSLSSLL",
        "2082-01-29 8 SLLLSLSSLSLSL",
        "2083-02-17 0 SLLSLSLSLSLS",
        "2084-02-06 0 LSLSLLSLSLSL",
        "2085-01-26 6 SLSSLLSLLSLSL",
        "2086-02-14 0 SLSSLSLLSLLS",
        "2087-02-03 0 LSLSSLSLSLLL",
        "2088-01-24 5 SLSLSSLSSLLLL",
        "2089-02-11 0 SLSLSSLSSLLS",
        "2090-01-30 9 LLLSLSSLSSLLS",
        "2091-02-18 0 LLSLSLSLSSLL",
        "2092-02-08 0 SLSLLSLSLSLS",
        "2093-01-27 7 LSLSLSLLSLSLS",
        "2094-02-15 0 LSSLSLLSLLSL",
        "2095-02-05 0 SLSSLSLSLLLS",
        "2096-01-25 5 LSLSSLSLSLLSL",
        "2097-02-12 0 LSLSSLSSLLSL",
        "2098-02-01 0 LLSLSSLSSLLS",
        "2099-01-21 4 LLLSLSSLSSLSL",
        "2100-02-09 0 LLSLSLSLSSLS",
        "2101-01-29 8 LLSLLSLSLSLSS",
        "2102-02-17 0 LSLLSLSLLSLS",
    ]);

    private readonly LunarYear[] _modern;
    private readonly long _modernUtcOffsetMs;

    private ChineseCalendar(string id, LunarYear[] modern, long modernUtcOffsetMs)
    {
        Id = id;
        _modern = modern;
        _modernUtcOffsetMs = modernUtcOffsetMs;
    }

    public static ChineseCalendar Chinese { get; } = new("chinese", s_china, UtcPlus8Ms);

    public static ChineseCalendar Dangi { get; } = new("dangi", s_korea, UtcPlus9Ms);

    public override string Id { get; }

    /// <summary>A lunar year: the epoch days of its first day, the ordinal of
    /// its leap month (0 for none), and a bit per 30-day month (bit 0 is month 1).</summary>
    private readonly record struct LunarYear(long NewYear, int LeapMonth, int LongMonths)
    {
        public int MonthCount => LeapMonth == 0 ? 12 : 13;

        public int DaysInMonth(int month) => ((LongMonths >> (month - 1)) & 1) == 1 ? 30 : 29;
    }

    private static LunarYear[] Parse(string[] rows)
    {
        var years = new LunarYear[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i].AsSpan();
            var newYear = TemporalMath.IsoDateToEpochDays(int.Parse(row[..4]), int.Parse(row[5..7]), int.Parse(row[8..10]));
            var rest = row[11..];
            var space = rest.IndexOf(' ');
            var leap = int.Parse(rest[..space]);
            var lengths = rest[(space + 1)..];
            var longMonths = 0;
            for (var m = 0; m < lengths.Length; m++)
            {
                if (lengths[m] == 'L')
                {
                    longMonths |= 1 << m;
                }
            }

            years[i] = new LunarYear(newYear, leap, longMonths);
        }

        return years;
    }

    private LunarYear Year(long year)
    {
        if (year >= FirstModernYear)
        {
            return year - FirstModernYear < _modern.Length
                ? _modern[year - FirstModernYear]
                : MeanYear(_modernUtcOffsetMs, year);
        }

        // Korea used the Qing-dynasty calendar before 1912.
        return year >= FirstQingYear ? s_qing[year - FirstQingYear] : MeanYear(BeijingMeanTimeMs, year);
    }

    private static long DayOf(long ms) => CalendarMath.FloorDiv(ms, MsPerDay);

    /// <summary>The latest moment <c>start + n * period</c> that falls on or before day <paramref name="epochDays"/>.</summary>
    private static long LatestOnOrBefore(long epochDays, long startMs, long periodMs) =>
        startMs + (CalendarMath.FloorDiv((epochDays * MsPerDay) - startMs + MsPerDay - 1, periodMs) * periodMs);

    /// <summary>A year by ICU4X's simplified rule (calendar/src/cal/east_asian_traditional/simple.rs):
    /// months start on the local day of a mean new moon, the winter solstice
    /// falls in month 11, and the first month in a sui (solstice to solstice)
    /// without a mean major solar term is the leap month.</summary>
    private static LunarYear MeanYear(long utcOffsetMs, long relatedIsoYear)
    {
        var dayBeforeYear = TemporalMath.IsoDateToEpochDays(relatedIsoYear, 1, 1) - 1;
        var majorTerm = LatestOnOrBefore(dayBeforeYear, s_solsticeMs + utcOffsetMs, MeanYearMs);
        var newMoon = LatestOnOrBefore(DayOf(majorTerm), s_newMoonMs + utcOffsetMs, MeanSynodicMonthMs);
        var nextNewMoon = newMoon + MeanSynodicMonthMs;

        // The solstice lies in month 11 of the previous year; skip months 11 and 12 and any leap month among them.
        var solarTerm = -2;
        var hadLeapInSui = false;
        while (solarTerm < 0 || (DayOf(nextNewMoon) <= DayOf(majorTerm) && !hadLeapInSui))
        {
            if (DayOf(nextNewMoon) <= DayOf(majorTerm) && !hadLeapInSui)
            {
                hadLeapInSui = true;
            }
            else
            {
                solarTerm++;
                majorTerm += MeanSolarTermMs;
            }

            (newMoon, nextNewMoon) = (nextNewMoon, nextNewMoon + MeanSynodicMonthMs);
        }

        var newYear = DayOf(newMoon);
        var leapMonth = 0;
        var longMonths = 0;
        while (solarTerm < 12 || (DayOf(nextNewMoon) <= DayOf(majorTerm) && !hadLeapInSui))
        {
            var index = solarTerm + (leapMonth == 0 ? 0 : 1);
            if (index < 13 && DayOf(nextNewMoon) - DayOf(newMoon) == 30)
            {
                longMonths |= 1 << index;
            }

            if (DayOf(nextNewMoon) <= DayOf(majorTerm) && !hadLeapInSui)
            {
                hadLeapInSui = true;
                leapMonth = solarTerm + 1;
            }
            else
            {
                solarTerm++;
                majorTerm += MeanSolarTermMs;
            }

            (newMoon, nextNewMoon) = (nextNewMoon, nextNewMoon + MeanSynodicMonthMs);
        }

        return new LunarYear(newYear, leapMonth, longMonths);
    }

    public override int MonthsInYear(int year) => Year(year).MonthCount;

    public override int DaysInMonth(int year, int month) => Year(year).DaysInMonth(month);

    public override bool InLeapYear(int year) => Year(year).LeapMonth != 0;

    public override long ToEpochDays(int year, int month, int day)
    {
        var info = Year(year);
        var days = info.NewYear + day - 1;
        for (var m = 1; m < month; m++)
        {
            days += info.DaysInMonth(m);
        }

        return days;
    }

    public override CalendarYmd FromEpochDays(long epochDays)
    {
        // Every lunar year starts in January or February of its related ISO year.
        var year = TemporalMath.EpochDaysToIsoDate(epochDays).Year;
        var info = Year(year);
        if (epochDays < info.NewYear)
        {
            year--;
            info = Year(year);
        }

        var day = epochDays - info.NewYear;
        var month = 1;
        for (var length = info.DaysInMonth(month); day >= length; length = info.DaysInMonth(month))
        {
            day -= length;
            month++;
        }

        return new CalendarYmd(year, month, (int)day + 1);
    }

    public override MonthCode MonthCodeOf(int year, int month)
    {
        var leap = Year(year).LeapMonth;
        if (leap == 0 || month < leap)
        {
            return new MonthCode(month, false);
        }

        return new MonthCode(month - 1, month == leap);
    }

    public override bool IsValidMonthCode(MonthCode code) => code.Number is >= 1 and <= 12;

    public override bool TryMonthFromCode(int year, MonthCode code, out int month)
    {
        var leap = Year(year).LeapMonth;
        month = leap != 0 && code.Number >= leap ? code.Number + 1 : code.Number;
        if (!code.IsLeap)
        {
            return true;
        }

        // A leap month the year lacks constrains to the common month with the same number.
        if (leap == code.Number + 1)
        {
            month = leap;
            return true;
        }

        return false;
    }

    public override (long Year, int Month) BalanceYearMonth(long year, long month)
    {
        if (month >= 1 && month <= MonthsInYear((int)year))
        {
            return (year, (int)month);
        }

        // Far outside the Temporal range only the year matters to the caller, which rejects it.
        var estimatedYears = (month - 1) * MeanSynodicMonthDays / 365.2425;
        if (Math.Abs(year + estimatedYears) > 2_000_000)
        {
            return (year + (long)estimatedYears, 1);
        }

        // Months start at new moons, so whole lunations between two new years count their months.
        var start = Year(year).NewYear;
        var y = (long)FromEpochDays(start + (long)((month - 1) * MeanSynodicMonthDays) + 15).Year;
        var m = month - (long)Math.Round((Year(y).NewYear - start) / MeanSynodicMonthDays);
        while (m < 1)
        {
            y--;
            m += Year(y).MonthCount;
        }

        int count;
        while (m > (count = Year(y).MonthCount))
        {
            m -= count;
            y++;
        }

        return (y, (int)m);
    }

    public override long MonthDayToReferenceEpochDays(CalendarFields fields, bool reject)
    {
        MonthCode code;
        int day;
        if (fields.Year is { } year)
        {
            (code, day) = RegulateMonthDayInYear(fields, year, reject);
        }
        else
        {
            code = fields.MonthCode!.Value;
            if (fields.Day!.Value > 30 && reject)
            {
                throw CalendarException.Range("day is out of range");
            }

            day = (int)Math.Min(fields.Day!.Value, 30);
        }

        var referenceYear = ReferenceYear(code, day);
        if (referenceYear == 0)
        {
            if (reject)
            {
                throw CalendarException.Range($"month code {code} and day {day} have no reference year");
            }

            code = new MonthCode(code.Number, false);
            referenceYear = ReferenceYear(code, day);
        }

        // The latest date in the ISO reference year; months 11 and 12 of the
        // previous lunar year can fall in January.
        for (var y = referenceYear; y >= referenceYear - 1; y--)
        {
            if (TryMonthFromCode(y, code, out var month) && day <= DaysInMonth(y, month))
            {
                var epochDays = ToEpochDays(y, month, day);
                if (TemporalMath.EpochDaysToIsoDate(epochDays).Year == referenceYear)
                {
                    return epochDays;
                }
            }
        }

        throw CalendarException.Range($"month code {code} and day {day} have no reference year");
    }

    /// <summary>The ISO reference year of a month code and day, or 0 where the
    /// table has none. Table 6 of Intl era and monthCode,
    /// https://tc39.es/proposal-intl-era-monthcode/#table-chinese-dangi-iso-reference-years.</summary>
    private int ReferenceYear(MonthCode code, int day)
    {
        var day30 = day == 30;
        if (!code.IsLeap)
        {
            return (code.Number, day30) switch
            {
                (1 or 4 or 11, true) => 1970,
                (3, true) => Id == "chinese" ? 1966 : 1968,
                (6 or 8, true) => 1971,
                _ => 1972,
            };
        }

        return (code.Number, day30) switch
        {
            (2, false) => 1947,
            (3, false) => 1966,
            (3, true) => 1955,
            (4, false) => 1963,
            (4, true) => 1944,
            (5, false) => 1971,
            (5, true) => 1952,
            (6, false) => 1960,
            (6, true) => 1941,
            (7, false) => 1968,
            (7, true) => 1938,
            (8, false) => 1957,
            (9, false) => 2014,
            (10, false) => 1984,
            (11, false) => day <= 10 ? 2033 : 2034,
            _ => 0,
        };
    }
}

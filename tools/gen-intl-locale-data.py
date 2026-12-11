#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Writes the C# source of the CLDR tables that Intl reads to stdout:
#   python3 tools/gen-intl-locale-data.py > src/Starling.Js/Intrinsics/IntlObj.LocaleData.cs
# It downloads its input from the unicode-org/cldr-json 49.0.0 release on GitHub (BASE below):
# cldr-core supplemental weekData, timeData and calendarPreferenceData, coverageLevels.json and
# scriptMetadata.json,
# cldr-numbers-full numbers.json of each locale with effective modern coverage and currencies.json
# of en, cldr-localenames-full localeDisplayNames.json of en, and cldr-units-full units.json and
# cldr-misc-full listPatterns.json of each locale in unit_locales, cldr-core supplemental
# metaZones.json, cldr-bcp47 timezone.json and cldr-dates-full timeZoneNames.json of en.
import datetime
import json
import textwrap
import urllib.request
from concurrent.futures import ThreadPoolExecutor

RELEASE = '49.0.0'
BASE = f'https://raw.githubusercontent.com/unicode-org/cldr-json/{RELEASE}/cldr-json/'


def fetch(path):
    with urllib.request.urlopen(BASE + path) as response:
        return json.load(response)


for package in ('cldr-core', 'cldr-numbers-full', 'cldr-localenames-full', 'cldr-units-full', 'cldr-misc-full',
                'cldr-bcp47', 'cldr-dates-full'):
    assert fetch(package + '/package.json')['version'] == RELEASE, package


def load(name, locale=None):
    paths = {
        'weekData.json': 'cldr-core/supplemental/weekData.json',
        'timeData.json': 'cldr-core/supplemental/timeData.json',
        'calendarPreferenceData.json': 'cldr-core/supplemental/calendarPreferenceData.json',
        'coverageLevels.json': 'cldr-core/coverageLevels.json',
        'scriptMetadata.json': 'cldr-core/scriptMetadata.json',
        'currencies.json': 'cldr-numbers-full/main/en/currencies.json',
        'localeDisplayNames.json': 'cldr-localenames-full/main/en/localeDisplayNames.json',
        'numbers': f'cldr-numbers-full/main/{locale}/numbers.json',
        'units': f'cldr-units-full/main/{locale}/units.json',
        'lists': f'cldr-misc-full/main/{locale}/listPatterns.json',
        'metaZones.json': 'cldr-core/supplemental/metaZones.json',
        'timezone.json': 'cldr-bcp47/bcp47/timezone.json',
        'timeZoneNames.json': 'cldr-dates-full/main/en/timeZoneNames.json',
    }
    return fetch(paths[name])


core = load('weekData.json')
version = core['supplemental']['version']['_cldrVersion']
week = core['supplemental']['weekData']
days = {'mon': 1, 'tue': 2, 'wed': 3, 'thu': 4, 'fri': 5, 'sat': 6, 'sun': 7}


def is_region(key):
    return (len(key) == 2 and key.isalpha() and key.isupper()) or (len(key) == 3 and key.isdigit())


first_day = {r: days[d] for r, d in week['firstDay'].items() if is_region(r)}
weekend_start = {r: days[d] for r, d in week['weekendStart'].items() if is_region(r)}
weekend_end = {r: days[d] for r, d in week['weekendEnd'].items() if is_region(r)}


def weekend(region):
    start = weekend_start.get(region, weekend_start['001'])
    end = weekend_end.get(region, weekend_end['001'])
    result = [start]
    while result[-1] != end:
        result.append(result[-1] % 7 + 1)
    return sorted(result)


default_weekend = weekend('001')
regions = sorted(set(first_day) | set(weekend_start) | set(weekend_end))
# Every region with week data keeps its first-day entry, so Intl can tell a region without week data
# from one whose data equals the 001 default.
first_day_data = [f'{r}:{first_day[r]}' for r in sorted(first_day) if r != '001']
weekend_data = [f'{r}:' + ','.join(map(str, weekend(r))) for r in regions if r != '001' and weekend(r) != default_weekend]
week_regions_listed = {r for r in first_day} | {e.split(':')[0] for e in weekend_data}
assert set(regions) - {'001'} <= week_regions_listed

hour_letters = {'h': 'h12', 'H': 'h23', 'K': 'h11', 'k': 'h24'}
time_data = load('timeData.json')['supplemental']['timeData']
default_hc = hour_letters[time_data['001']['_preferred']]


def is_language_region(key):
    language, _, region = key.partition('-')
    return language.isalpha() and language.islower() and is_region(region)


# Every region and language-region with time data keeps its entry, so an override region whose data
# equals the 001 default still wins over the locale's own region.
hour_cycle_data = [f'{r}:{hour_letters[v["_preferred"]]}' for r, v in sorted(time_data.items())
                   if (is_region(r) or is_language_region(r)) and r != '001']
assert len(hour_cycle_data) == len(time_data) - 1

bcp47_calendar = {'gregorian': 'gregory', 'ethiopic-amete-alem': 'ethioaa'}
# Intl resolves "islamic" and "islamic-rgsa" to another calendar, so neither is an available calendar.
unavailable_calendars = {'islamic', 'islamic-rgsa'}
cal_pref = load('calendarPreferenceData.json')['supplemental']['calendarPreferenceData']


def calendars(region):
    names = [bcp47_calendar.get(c, c) for c in cal_pref.get(region, cal_pref['001'])]
    return [c for c in names if c not in unavailable_calendars]


default_calendars = calendars('001')
calendar_data = [f'{r}:' + ','.join(calendars(r)) for r in sorted(cal_pref) if is_region(r) and r != '001']

modern = sorted(k for k, v in load('coverageLevels.json')['effectiveCoverageLevels'].items() if v == 'modern')
with ThreadPoolExecutor(16) as pool:
    numbers_by_locale = dict(zip(modern, pool.map(lambda l: load('numbers', l), modern)))
default_nu = {}
for locale in modern:
    main = numbers_by_locale[locale]['main']
    default_nu[locale] = main[next(iter(main))]['numbers']['defaultNumberingSystem']


def inherited_nu(locale):
    # Intl looks up language-script-region, language-script, language-region, then language.
    while '-' in locale:
        locale = locale.rsplit('-', 1)[0]
        if locale in default_nu:
            return default_nu[locale]
    return 'latn'


numbering_data = [f'{l}:{nu}' for l, nu in sorted(default_nu.items()) if nu != inherited_nu(l)]

native_nu = {}
for locale in modern:
    main = numbers_by_locale[locale]['main']
    native_nu[locale] = main[next(iter(main))]['numbers'].get('otherNumberingSystems', {}).get('native', 'latn')


def inherited_native_nu(locale):
    while '-' in locale:
        locale = locale.rsplit('-', 1)[0]
        if locale in native_nu:
            return native_nu[locale]
    return 'latn'


native_numbering_data = [f'{l}:{nu}' for l, nu in sorted(native_nu.items()) if nu != inherited_native_nu(l)]

script_metadata = load('scriptMetadata.json')['scriptMetadata']
rtl_scripts = sorted(s for s, v in script_metadata.items() if v.get('rtl') == 'YES')
ltr_scripts = sorted(s for s, v in script_metadata.items() if v.get('rtl') == 'NO')

currencies = load('currencies.json')['main']['en']['numbers']['currencies']
currency_data = [f'{code}={c["displayName"]}' for code, c in sorted(currencies.items())]
calendar_names = load('localeDisplayNames.json')['main']['en']['localeDisplayNames']['types']['calendar']
calendar_name_data = [f'{bcp47_calendar.get(k, k)}={v}' for k, v in sorted(calendar_names.items())
                      if not k.startswith('_') and '-alt-' not in k]

# Locales whose duration unit names, unit list patterns and number symbols Intl carries in full.
unit_locales = ['de', 'es', 'sr', 'zh']
duration_units = ['year', 'month', 'week', 'day', 'hour', 'minute', 'second',
                  'millisecond', 'microsecond', 'nanosecond']
widths = ['long', 'short', 'narrow']
number_symbol_data = []
unit_list_data = []
duration_unit_data = []
for locale in unit_locales:
    numbers = load('numbers', locale)['main'][locale]['numbers']
    symbols = numbers['symbols-numberSystem-latn']
    number_symbol_data.append('|'.join([locale, symbols['decimal'], symbols['group'],
                                        numbers['minimumGroupingDigits'], symbols['timeSeparator']]))
    lists = load('lists', locale)['main'][locale]['listPatterns']
    for width in widths:
        key = 'listPattern-type-unit' + ('' if width == 'long' else '-' + width)
        p = lists[key]
        assert p['start'] == p['middle'], (locale, width)
        seps = [p[k].removeprefix('{0}').removesuffix('{1}') for k in ('2', 'middle', 'end')]
        unit_list_data.append('|'.join([locale, width] + seps))
    units = load('units', locale)['main'][locale]['units']
    for unit in duration_units:
        for width in widths:
            u = units[width]['duration-' + unit]
            forms = [u.get('unitPattern-count-' + c, '') for c in ('one', 'few', 'other')]
            assert forms[2] and all('|' not in f for f in forms), (locale, unit, width)
            duration_unit_data.append('|'.join([locale, unit, width] + forms))

# Metazone periods per zone, keyed by the CLDR zone and every IANA alias of it.
zone_aliases = {}
for value in load('timezone.json')['keyword']['u']['tz'].values():
    if isinstance(value, dict) and '_alias' in value:
        names = value['_alias'].split() + ([value['_iana']] if '_iana' in value else [])
        zone_aliases[names[0]] = set(names)


def epoch_second(stamp):
    pattern = '%Y-%m-%d %H:%M:%S' if stamp.count(':') == 2 else '%Y-%m-%d %H:%M'
    return int(datetime.datetime.strptime(stamp, pattern).replace(tzinfo=datetime.timezone.utc).timestamp())


def offset_minutes(offset):
    sign = -1 if offset[0] == '-' else 1
    hours, _, minutes = offset[1:].partition(':')
    return str(sign * (int(hours) * 60 + int(minutes or 0)))


def period(uses):
    fields = [uses['_mzone'],
              str(epoch_second(uses['_from'])) if '_from' in uses else '',
              str(epoch_second(uses['_to'])) if '_to' in uses else '',
              offset_minutes(uses['_stdOffset']) if '_stdOffset' in uses else '',
              offset_minutes(uses['_dstOffset']) if '_dstOffset' in uses else '']
    return '/'.join(fields).rstrip('/')


zone_periods = {}


def collect_zones(node, prefix):
    for key, value in node.items():
        if isinstance(value, list):
            zone_periods[prefix + key] = value
        else:
            collect_zones(value, prefix + key + '/')


collect_zones(load('metaZones.json')['supplemental']['metaZones']['metazoneInfo']['timezone'], '')
zone_metazone_data = []
for zone in sorted(zone_periods):
    uses = [entry['usesMetazone'] for entry in zone_periods[zone]]
    assert all(set(u) <= {'_mzone', '_from', '_to', '_stdOffset', '_dstOffset'} for u in uses), zone
    periods = ','.join(period(u) for u in uses)
    for name in sorted(zone_aliases.get(zone, set()) | {zone}):
        zone_metazone_data.append(name + '=' + periods)

metazone_name_data = []
for metazone, names in sorted(load('timeZoneNames.json')['main']['en']['dates']['timeZoneNames']['metazone'].items()):
    if 'long' in names:
        long = names['long']
        metazone_name_data.append(
            metazone + '=' + '|'.join(long.get(kind, '') for kind in ('generic', 'standard', 'daylight')))

for entry in currency_data + calendar_name_data:
    assert '|' not in entry, entry
for entry in number_symbol_data + unit_list_data + duration_unit_data + metazone_name_data:
    assert ';' not in entry, entry


def const(name, items, sep, doc):
    lines = textwrap.wrap(sep.join(items), 110, break_long_words=False, break_on_hyphens=False,
                          drop_whitespace=False)
    body = ' +\n'.join('        "' + line + '"' for line in lines)
    return f'    /// <summary>{doc}</summary>\n    private const string {name} =\n{body};\n'


parts = [
    const('CldrFirstDayByRegion', first_day_data, ' ',
          'Region with week data:first day of the week (1 Monday to 7 Sunday); '
          f'regions without week data use 001, which starts on day {first_day["001"]}.'),
    const('CldrWeekendByRegion', weekend_data, ' ',
          'Region:weekend days; unlisted regions use ' + ','.join(map(str, default_weekend)) + '.'),
    const('CldrHourCycleByRegion', hour_cycle_data, ' ',
          'Region or language-region with time data:preferred hour cycle; '
          f'locales without time data use {default_hc}.'),
    const('CldrCalendarsByRegion', calendar_data, ' ',
          'Region with calendar preference data:preferred calendars, most preferred first; '
          'regions without data use ' + ','.join(default_calendars) + '.'),
    const('CldrNumberingSystemByLocale', numbering_data, ' ',
          'Effective modern-coverage locale:default numbering system where it differs from its truncated parent; unlisted locales without a listed parent use latn.'),
    const('CldrNativeNumberingSystemByLocale', native_numbering_data, ' ',
          'Effective modern-coverage locale:native numbering system where it differs from its truncated parent; unlisted locales without a listed parent use latn.'),
    const('CldrRtlScripts', rtl_scripts, ' ', 'Scripts whose script metadata marks them right to left.'),
    const('CldrLtrScripts', ltr_scripts, ' ', 'Scripts whose script metadata marks them left to right.'),
    const('CldrEnCurrencyNames', currency_data, '|', 'English currency display names, code=name, separated by |.'),
    const('CldrEnCalendarNames', calendar_name_data, '|', 'English calendar display names, type=name, separated by |.'),
    const('CldrUnitLocaleNumbers', number_symbol_data, ';',
          'locale|decimal|group|minimum grouping digits|time separator, separated by ;.'),
    const('CldrUnitListPatterns', unit_list_data, ';',
          'locale|width|pair separator|middle separator|end separator of the unit list patterns, separated by ;.'),
    const('CldrDurationUnitPatterns', duration_unit_data, ';',
          'locale|unit|width|one|few|other duration unit patterns, empty when CLDR uses other, separated by ;.'),
    const('CldrZoneMetazones', zone_metazone_data, ' ',
          'zone=metazone/from/to/standard offset/daylight offset,... for each CLDR zone and its IANA aliases; '
          'from and to are epoch seconds, offsets are minutes, and empty fields are unbounded or absent.'),
    const('CldrEnMetazoneLongNames', metazone_name_data, ';',
          'English long metazone names, metazone=generic|standard|daylight, empty when CLDR has none, separated by ;.'),
]

print(f'''// <auto-generated>
// Unicode CLDR {version} (unicode-org/cldr-json): supplemental weekData, timeData and
// calendarPreferenceData, script metadata, default and native numbering systems,
// English display names, and the duration units, unit list patterns and number
// symbols of the locales in unit_locales, metazones and English long metazone names.
// Generated by `python3 tools/gen-intl-locale-data.py` from cldr-json {RELEASE}.
// </auto-generated>

namespace Starling.Js.Intrinsics;

public static partial class IntlObj
{{
''' + '\n'.join(parts) + '}')

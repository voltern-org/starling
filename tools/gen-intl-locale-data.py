#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Writes the C# source of the CLDR tables that Intl reads to stdout:
#   python3 tools/gen-intl-locale-data.py <cldr-json-dir> > src/Starling.Js/Intrinsics/IntlObj.LocaleData.cs
# <cldr-json-dir> holds files of one unicode-org/cldr-json release:
#   weekData.json, timeData.json, calendarPreferenceData.json, coverageLevels.json (cldr-core),
#   currencies.json (cldr-numbers-full/main/en), localeDisplayNames.json (cldr-localenames-full/main/en),
#   numbers/<locale>.json (cldr-numbers-full/main/<locale>/numbers.json for each modern locale).
import json
import os
import sys
import textwrap

root = sys.argv[1]


def load(*parts):
    with open(os.path.join(root, *parts), encoding='utf-8') as f:
        return json.load(f)


core = load('weekData.json')
version = core['supplemental']['version']['_cldrVersion']
week = core['supplemental']['weekData']
days = {'mon': 1, 'tue': 2, 'wed': 3, 'thu': 4, 'fri': 5, 'sat': 6, 'sun': 7}


def is_region(key):
    return (len(key) == 2 and key.isalpha() and key.isupper()) or (len(key) == 3 and key.isdigit())


first_day = {r: days[d] for r, d in week['firstDay'].items() if is_region(r) and '-' not in r}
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
first_day_data = [f'{r}:{first_day[r]}' for r in sorted(first_day) if r != '001' and first_day[r] != first_day['001']]
weekend_data = [f'{r}:' + ','.join(map(str, weekend(r))) for r in regions if r != '001' and weekend(r) != default_weekend]

hour_letters = {'h': 'h12', 'H': 'h23', 'K': 'h11', 'k': 'h24'}
time_data = load('timeData.json')['supplemental']['timeData']
default_hc = hour_letters[time_data['001']['_preferred']]
hour_cycle_data = [f'{r}:{hour_letters[v["_preferred"]]}' for r, v in sorted(time_data.items())
                   if is_region(r) and r != '001' and hour_letters[v['_preferred']] != default_hc]

bcp47_calendar = {'gregorian': 'gregory', 'ethiopic-amete-alem': 'ethioaa'}
# Intl resolves "islamic" and "islamic-rgsa" to another calendar, so neither is an available calendar.
unavailable_calendars = {'islamic', 'islamic-rgsa'}
cal_pref = load('calendarPreferenceData.json')['supplemental']['calendarPreferenceData']


def calendars(region):
    names = [bcp47_calendar.get(c, c) for c in cal_pref.get(region, cal_pref['001'])]
    return [c for c in names if c not in unavailable_calendars]


default_calendars = calendars('001')
calendar_data = [f'{r}:' + ','.join(calendars(r)) for r in sorted(cal_pref)
                 if is_region(r) and r != '001' and calendars(r) != default_calendars]

modern = sorted(k for k, v in load('coverageLevels.json')['coverageLevels'].items() if v == 'modern')
numbering_data = []
for locale in modern:
    main = load('numbers', locale + '.json')['main']
    nu = main[next(iter(main))]['numbers']['defaultNumberingSystem']
    if nu != 'latn':
        numbering_data.append(f'{locale}:{nu}')

currencies = load('currencies.json')['main']['en']['numbers']['currencies']
currency_data = [f'{code}={c["displayName"]}' for code, c in sorted(currencies.items())]
calendar_names = load('localeDisplayNames.json')['main']['en']['localeDisplayNames']['types']['calendar']
calendar_name_data = [f'{bcp47_calendar.get(k, k)}={v}' for k, v in sorted(calendar_names.items())
                      if not k.startswith('_') and '-alt-' not in k]

for entry in currency_data + calendar_name_data:
    assert '|' not in entry, entry


def const(name, items, sep, doc):
    lines = textwrap.wrap(sep.join(items), 110, break_long_words=False, break_on_hyphens=False,
                          drop_whitespace=False)
    body = ' +\n'.join('        "' + line + '"' for line in lines)
    return f'    /// <summary>{doc}</summary>\n    private const string {name} =\n{body};\n'


parts = [
    const('CldrFirstDayByRegion', first_day_data, ' ',
          f'Region:first day of the week (1 Monday to 7 Sunday); unlisted regions start on day {first_day["001"]}.'),
    const('CldrWeekendByRegion', weekend_data, ' ',
          'Region:weekend days; unlisted regions use ' + ','.join(map(str, default_weekend)) + '.'),
    const('CldrHourCycleByRegion', hour_cycle_data, ' ',
          f'Region:preferred hour cycle; unlisted regions use {default_hc}.'),
    const('CldrCalendarsByRegion', calendar_data, ' ',
          'Region:preferred calendars, most preferred first; unlisted regions use ' + ','.join(default_calendars) + '.'),
    const('CldrNumberingSystemByLocale', numbering_data, ' ',
          'Modern-coverage locale:default numbering system; unlisted locales use latn.'),
    const('CldrEnCurrencyNames', currency_data, '|', 'English currency display names, code=name, separated by |.'),
    const('CldrEnCalendarNames', calendar_name_data, '|', 'English calendar display names, type=name, separated by |.'),
]

print(f'''// <auto-generated>
// Unicode CLDR {version} (unicode-org/cldr-json): supplemental weekData, timeData and
// calendarPreferenceData, default numbering systems and English display names.
// Generated by tools/gen-intl-locale-data.py.
// </auto-generated>

namespace Starling.Js.Intrinsics;

public static partial class IntlObj
{{
''' + '\n'.join(parts) + '}')

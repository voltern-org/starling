#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Writes the C# source of the CLDR tables that Intl reads to stdout:
#   python3 tools/gen-intl-locale-data.py > src/Starling.Js/Intrinsics/IntlObj.LocaleData.cs
# It downloads its input from the unicode-org/cldr-json 49.0.0 release on GitHub (BASE below):
# cldr-core supplemental weekData, timeData and calendarPreferenceData and coverageLevels.json,
# cldr-numbers-full numbers.json of each locale with effective modern coverage and currencies.json
# of en, cldr-localenames-full localeDisplayNames.json of en, and cldr-units-full units.json and
# cldr-misc-full listPatterns.json of each locale in unit_locales.
import json
import textwrap
import urllib.request
from concurrent.futures import ThreadPoolExecutor

RELEASE = '49.0.0'
BASE = f'https://raw.githubusercontent.com/unicode-org/cldr-json/{RELEASE}/cldr-json/'


def fetch(path):
    with urllib.request.urlopen(BASE + path) as response:
        return json.load(response)


for package in ('cldr-core', 'cldr-numbers-full', 'cldr-localenames-full', 'cldr-units-full', 'cldr-misc-full'):
    assert fetch(package + '/package.json')['version'] == RELEASE, package


def load(name, locale=None):
    paths = {
        'weekData.json': 'cldr-core/supplemental/weekData.json',
        'timeData.json': 'cldr-core/supplemental/timeData.json',
        'calendarPreferenceData.json': 'cldr-core/supplemental/calendarPreferenceData.json',
        'coverageLevels.json': 'cldr-core/coverageLevels.json',
        'currencies.json': 'cldr-numbers-full/main/en/currencies.json',
        'localeDisplayNames.json': 'cldr-localenames-full/main/en/localeDisplayNames.json',
        'numbers': f'cldr-numbers-full/main/{locale}/numbers.json',
        'units': f'cldr-units-full/main/{locale}/units.json',
        'lists': f'cldr-misc-full/main/{locale}/listPatterns.json',
    }
    return fetch(paths[name])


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

for entry in currency_data + calendar_name_data:
    assert '|' not in entry, entry
for entry in number_symbol_data + unit_list_data + duration_unit_data:
    assert ';' not in entry, entry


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
          'Effective modern-coverage locale:default numbering system where it differs from its truncated parent; unlisted locales without a listed parent use latn.'),
    const('CldrEnCurrencyNames', currency_data, '|', 'English currency display names, code=name, separated by |.'),
    const('CldrEnCalendarNames', calendar_name_data, '|', 'English calendar display names, type=name, separated by |.'),
    const('CldrUnitLocaleNumbers', number_symbol_data, ';',
          'locale|decimal|group|minimum grouping digits|time separator, separated by ;.'),
    const('CldrUnitListPatterns', unit_list_data, ';',
          'locale|width|pair separator|middle separator|end separator of the unit list patterns, separated by ;.'),
    const('CldrDurationUnitPatterns', duration_unit_data, ';',
          'locale|unit|width|one|few|other duration unit patterns, empty when CLDR uses other, separated by ;.'),
]

print(f'''// <auto-generated>
// Unicode CLDR {version} (unicode-org/cldr-json): supplemental weekData, timeData and
// calendarPreferenceData, default numbering systems, English display names, and the
// duration units, unit list patterns and number symbols of the locales in unit_locales.
// Generated by `python3 tools/gen-intl-locale-data.py` from cldr-json {RELEASE}.
// </auto-generated>

namespace Starling.Js.Intrinsics;

public static partial class IntlObj
{{
''' + '\n'.join(parts) + '}')

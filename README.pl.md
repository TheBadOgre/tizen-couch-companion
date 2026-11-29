# Couch Companion

Telewizor Samsung (Tizen), który podąża za komputerem z Windows używanym jako konsola w salonie
(Steam Big Picture). Karty graficzne nie mają HDMI-CEC, więc działa to przez sieć domową: bez
chmury, konta i dodatkowego sprzętu.

[English](README.md)

| Komputer | Telewizor |
|---|---|
| zasypia (także ze Steam) | gaśnie, tylko gdy pokazuje komputer |
| wybudzony przez człowieka | włącza się i przełącza na wejście komputera |
| budzi się sam (aktualizacje Windows) | bez zmian |
| wyłącza się / uruchamia ponownie | gaśnie / zostaje włączony (do wyboru) |

Opcjonalnie: włączanie telewizora myszą lub klawiaturą; ponowne wyłączanie telewizora, który sam
włączył się po wyłączeniu pilotem; włączanie telewizora kilka sekund po wybudzeniu (domyślnie 20),
dla kart AMD, które inaczej nie dają obrazu (domyślnie włączone przy karcie AMD).

## Instalacja

1. Na telewizorze, *Ustawienia > Ogólne > Sieć > Ustawienia eksperckie*: włącz **Włączanie
   z urządzeniem mobilnym** i **IP Remote**. Wyłącz **Start with Smart Hub Home** (*Ogólne
   i prywatność > Opcja ekranu startowego*; starsze TV: *Funkcje Smart > Uruchom automatycznie
   Smart Hub*). Ta sama sieć co komputer, najlepiej kabel.
2. Uruchom **`Setup.cmd`** (uprawnienia administratora). Buduje aplikację instalacyjną kompilatorem
   wbudowanym w Windows.
3. **Znajdź** telewizor, wybierz wejście komputera, **Instaluj**, zaakceptuj komunikaty na TV.

Ta sama aplikacja aktualizuje i odinstalowuje.

## Aplikacje na telewizorze

Przy otwartej aplikacji telewizor nadal podaje wejście HDMI komputera. Couch Companion sprawdza
wbudowaną listę (YouTube, Netflix, Prime Video, Disney+, Spotify, Apple TV, HBO Max, Plex,
przeglądarka); otwarta aplikacja oznacza „nie komputer”. Inne aplikacje: dopisz ich identyfikatory
ze sklepu Samsunga w `C:\ProgramData\CouchCompanion\config.json` (uprawnienia administratora):

```json
"tvApps": ["<id aplikacji>"]
```

Sprawdzenie identyfikatora: `http://<IP telewizora>:8001/api/v2/applications/<id>` (`"visible": true`,
gdy jest na ekranie). Zmiana działa w ciągu 10 minut.

## Obsługiwane telewizory

Windows 10/11.

| TV | Tizen | Efekt |
|---|---|---|
| 2023+ | 7.0+ | wszystko (testowane: QE55Q80C) |
| 2020-2022 | 5.5-6.5 | wszystko |
| 2018-2019 | 4.0-5.0 | tylko włącz/wyłącz: bez przełączania wejścia, gaśnie przy uśpieniu niezależnie od obrazu |
| 2016-2017 | 2.4-3.0 | nieobsługiwane |

Przełączanie wejścia wymaga *IP Remote*. Niektóre modele go nie mają (np. The Frame 2024): telewizor
nadal podąża za komputerem, wejście się nie zmienia.

## Więcej

- Jak to działa (po angielsku): [docs/how-it-works.md](docs/how-it-works.md)
- Logi: `C:\ProgramData\CouchCompanion`, `%LOCALAPPDATA%\CouchCompanion`

## Autorzy

**TheBadOgre**, vibecoded with love. Na bazie
[SamsungTV-Companion](https://github.com/leovicyto/SamsungTV-Companion) autorstwa **leovicyto**. Licencja MIT.

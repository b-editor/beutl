# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / __Polski__ / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Twórz. Animuj. Nadaj własny styl.**

Beutl (wymowa: /bjútəl/) to darmowe oprogramowanie open source do edycji i kompozycji wideo dla systemów **Windows, macOS i Linux**. Łącz wideo, kształty, tekst i dźwięk za pomocą klatek kluczowych, grafów węzłów, efektów i shaderów.

[Pobierz](https://beutl.beditor.net/en#download) · [Strona internetowa](https://beutl.beditor.net/en) · [Dokumentacja](https://docs.beutl.beditor.net) · [Rozszerzenia](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_Edytor Beutl: dopracowywanie gotowej animacji typograficznej za pomocą odsłaniania przez kadrowanie, klatek kluczowych, symetrycznych uchwytów splajnu, powiększenia z easingiem i wyrównania tekstu, a następnie odtworzenie gotowego efektu._

## 📖 Funkcje

![Edytor Beutl z podglądem animacji typograficznej i jej warstwową osią czasu](../../../assets/screenshots/screenshot-light-dark.png)

_Animacja typograficzna w Beutl. Obraz pochodzi z wersji rozwojowej._

### Oś czasu i kompozycja

Układaj wideo, kształty, tekst i dźwięk jako osobne warstwy na osi czasu. Zagnieżdżaj sceny, aby złożone kompozycje były uporządkowane, i korzystaj z edycji nieniszczącej oraz cofania zmian.

### Grafy węzłów

Łącz kształty, efekty, wartości losowe i przełączniki, aby budować proceduralne obrazy. Zmień wartość, a połączone węzły przeniosą zmianę na całą kompozycję.

### Klatki kluczowe i easing

Animuj pojedyncze obiekty, od zanikania i przesuwania po kinetyczną typografię. Kształtuj rytm za pomocą funkcji easing, takich jak Back, Bounce i Elastic, lub dopracowuj ruch krzywymi splajn.

### Efekty, shadery i skrypty

Układaj w stos wbudowane efekty, takie jak rozmycie, cienie, LUT-y, chroma key, sortowanie pikseli i mapy przemieszczeń. Pisz shadery w SKSL lub GLSL oraz skrypty w C#, gdy potrzebujesz efektu niestandardowego.

### Dźwięk i wizualizatory

Miksuj muzykę i efekty dźwiękowe za pomocą korektora, kompresora, limitera i opóźnienia. Zamieniaj dźwięk w obraz dzięki wizualizatorom przebiegu, widma i spektrogramu.

### Tekst i typografia

Stylizuj tekst za pomocą znaczników grubości, kursywy, rozmiaru, koloru i odstępów między literami. Twórz napisy i podpisy lub dziel tekst na pojedyncze znaki i animuj je klatkami kluczowymi.

### Renderowanie GPU i eksport

Korzystaj z renderowania GPU opartego na Vulkan, z MoltenVK w systemie macOS i programowym trybem zapasowym, gdy GPU jest niedostępny. Pracuj na podglądach w zmniejszonej skali, a następnie eksportuj z supersamplingiem. Obsługiwane formaty wyjściowe to m.in. MP4, MOV, MKV i WebM.

### Więcej narzędzi twórczych

- **Kształty i pędzle:** krzywe Béziera, łuki, gradienty oraz pędzle obrazowe, kafelkowe i szumowe.
- **Cząsteczki:** emitery do efektów takich jak ogień, dym i iskry.
- **Korekcja kolorów:** krzywe tonalne, LUT-y `.cube` oraz zarządzanie kolorem HDR / o szerokiej gamie.
- **Wyrażenia:** łącz właściwości i obliczaj parametry na podstawie innych wartości.
- **Sceny 3D:** łącz kompozycje 2D z kamerami, oświetleniem, siatkami i materiałami PBR.

### Agenci AI

Agent AI może zbudować montaż w otwartym projekcie, podczas gdy ty to obserwujesz. Wszystko, co tworzy, trafia na oś czasu jako zwykłe warstwy, klatki kluczowe i efekty, więc w dowolnym momencie możesz przejąć kontrolę i pracować dalej. Jego edycje i Twoje współdzielą jedną historię cofania.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_Karta Agent w Beutl odtwarzająca nagrane edycje agenta w przyspieszonym tempie. Agent poprawia usterkę znalezioną we własnym renderze, a następnie ten sam projekt jest dopracowywany ręcznie._

Aby używać agenta poza kartą Agent, wybierz **Zainstaluj** obok swojego klienta w **Ustawienia → Agenci AI → Agenci zewnętrzni**, aby zarejestrować `beutl-agent`. Jeśli klienta nie ma na liście, użyj **Wybierz miejsce instalacji**. W niektórych klientach, na przykład OpenCode, Beutl nie może zarejestrować serwera: dodaj go w ustawieniach samego klienta, używając polecenia widocznego w **Wybierz miejsce instalacji → Zaawansowane**. Klienci obsługujący Skills przez MCP wykrywają dołączone umiejętności przez to połączenie. Narzędzie `get_started` podaje identyfikatory URI zasobów, a opcja **Umiejętności** instaluje kopie lokalne. [Rozszerzenie MCP Skills](https://github.com/modelcontextprotocol/ext-skills)

### Rozszerzenia

Dodawaj efekty, obiekty, kodeki i elementy interfejsu przez [sklep z rozszerzeniami](https://beutl.beditor.net/en/store). Możesz też tworzyć i publikować własne rozszerzenia.

### Kontrola wersji

Śledź historię edycji projektu w Git, przywracaj wcześniejsze wersje, twórz eksperymentalne gałęzie i twórz kopie zapasowe pracy w zdalnym repozytorium bez opuszczania Beutl.

## 📥 Instalacja

Wybierz plik do pobrania dla swojego systemu operacyjnego na [stronie internetowej](https://beutl.beditor.net/en#download), a następnie postępuj zgodnie z [przewodnikiem instalacji](https://docs.beutl.beditor.net/get-started/install). Informacje o wydaniach i poprzednie wersje są dostępne w [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Rozwój

Uruchom aplikację z katalogu głównego repozytorium za pomocą dołączonych skryptów, które nie wymagają globalnego narzędzia Nuke.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Uruchamia to `src/Beutl` w konfiguracji Debug, automatycznie wybierając `net11.0-windows` w systemie Windows i `net11.0` w macOS/Linux. Jeśli globalne narzędzie Nuke jest już zainstalowane, możesz też użyć `nuke dev`.

[Kod źródłowy starej wersji (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Licencja

Ten projekt jest udostępniany na **licencji MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** to osobny plik wykonywalny, który łączy się z FFmpeg na licencji GPL i jest dystrybuowany na **licencji GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Działa jako niezależny proces i komunikuje się z główną aplikacją przez IPC, więc GPL nie obejmuje pozostałej części kodu.

## Patroni

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)

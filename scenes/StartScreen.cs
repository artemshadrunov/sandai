using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;

public partial class StartScreen : Control
{
    private const string ChapterPath = "res://chapters/chapter_001.json";
    private const int AnswerLimit = 1000;

    private enum Screen { Menu, Briefing, Question, Evaluation, Results }

    private readonly CancellationTokenSource _lifetime = new();
    private readonly OllamaClient _ollama = new();
    private readonly List<Answer> _answers = new();
    private Chapter _chapter = null!;
    private Screen _screen;
    private Label _title = null!;
    private Label _content = null!;
    private ScrollContainer _scroll = null!;
    private TextEdit _response = null!;
    private Label _counter = null!;
    private Button _action = null!;
    private Button _restart = null!;

    public override void _Ready()
    {
        _title = GetNode<Label>("Margin/Panel/Title");
        _scroll = GetNode<ScrollContainer>("Margin/Panel/Scroll");
        _content = _scroll.GetNode<Label>("Content");
        _response = GetNode<TextEdit>("Margin/Panel/Response");
        _counter = GetNode<Label>("Margin/Panel/Counter");
        _action = GetNode<Button>("Margin/Panel/Action");
        _restart = GetNode<Button>("Margin/Panel/Restart");
        _response.TextChanged += UpdateAnswer;
        _action.Pressed += Advance;
        _restart.Pressed += ShowMenu;

        try
        {
            _chapter = LoadChapter();
            ShowMenu();
        }
        catch (JsonException error)
        {
            GD.PushError($"Ошибка загрузки главы: {error.Message}");
            ShowScreen(Screen.Menu, "Sandai", "Не удалось загрузить первую главу.", "Новая игра");
            _action.Disabled = true;
        }
    }

    public override void _ExitTree()
    {
        _lifetime.Cancel();
        _ollama.Dispose();
        _lifetime.Dispose();
    }

    private static Chapter LoadChapter()
    {
        string json = Godot.FileAccess.GetFileAsString(ChapterPath);
        Chapter? chapter = JsonSerializer.Deserialize<Chapter>(json, ChapterEvaluator.JsonOptions);
        if (chapter == null || string.IsNullOrWhiteSpace(chapter.Id) ||
            string.IsNullOrWhiteSpace(chapter.Title) || string.IsNullOrWhiteSpace(chapter.Briefing) ||
            chapter.Questions.Length == 0 ||
            chapter.Questions.Any(question => question == null ||
                string.IsNullOrWhiteSpace(question.Id) || string.IsNullOrWhiteSpace(question.Text)) ||
            chapter.Questions.Select(question => question.Id).Distinct().Count() != chapter.Questions.Length)
        {
            throw new JsonException("Глава должна содержать брифинг и вопросы с уникальными идентификаторами.");
        }

        return chapter;
    }

    private void ShowScreen(Screen screen, string title, string content, string action)
    {
        _screen = screen;
        _title.Text = title;
        _content.Text = content;
        _scroll.ScrollVertical = 0;
        _response.Visible = screen == Screen.Question;
        _counter.Visible = _response.Visible;
        _restart.Hide();
        _action.Text = action;
        _action.Disabled = false;
    }

    private void ShowMenu()
    {
        _answers.Clear();
        _response.Clear();
        ShowScreen(Screen.Menu, "Sandai", "Пресс-конференция Sandai", "Новая игра");
    }

    private void ShowQuestion()
    {
        int index = _answers.Count;
        _response.Clear();
        ShowScreen(Screen.Question, $"Вопрос {index + 1} из {_chapter.Questions.Length}",
            _chapter.Questions[index].Text, "Ответить");
        UpdateAnswer();
        _response.GrabFocus();
    }

    private void UpdateAnswer()
    {
        if (_screen != Screen.Question)
            return;

        string text = _response.Text;
        int length = 0;
        int offset = 0;
        foreach (Rune character in text.EnumerateRunes())
        {
            if (length == AnswerLimit)
            {
                int line = _response.GetCaretLine();
                int column = _response.GetCaretColumn();
                text = text[..offset];
                _response.Text = text;
                line = Math.Min(line, _response.GetLineCount() - 1);
                _response.SetCaretLine(line);
                _response.SetCaretColumn(Math.Min(column, _response.GetLine(line).EnumerateRunes().Count()));
                break;
            }

            length++;
            offset += character.Utf16SequenceLength;
        }

        _counter.Text = $"{length} / {AnswerLimit}";
        _action.Disabled = string.IsNullOrWhiteSpace(text);
    }

    private async void Advance()
    {
        switch (_screen)
        {
            case Screen.Menu:
                ShowScreen(Screen.Briefing, _chapter.Title, _chapter.Briefing, "Продолжить");
                break;
            case Screen.Briefing:
                ShowQuestion();
                break;
            case Screen.Question:
                UpdateAnswer();
                if (_action.Disabled)
                    return;

                Question question = _chapter.Questions[_answers.Count];
                _answers.Add(new Answer(question.Id, question.Text, _response.Text));
                if (_answers.Count < _chapter.Questions.Length)
                    ShowQuestion();
                else
                    await EvaluateChapterAsync();
                break;
            case Screen.Evaluation:
                await EvaluateChapterAsync();
                break;
            case Screen.Results:
                ShowMenu();
                break;
        }
    }

    private async Task EvaluateChapterAsync()
    {
        CancellationToken cancellationToken = _lifetime.Token;
        ShowScreen(Screen.Evaluation, _chapter.Title, "Подключаемся к локальной Ollama…", "Оценивание…");
        _action.Disabled = true;
        try
        {
            await _ollama.EnsureServerAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _content.Text = "Qwen оценивает ответы главы…";
            var timer = Stopwatch.StartNew();
            IReadOnlyDictionary<string, Evaluation> results =
                await ChapterEvaluator.EvaluateAsync(_ollama, _answers, cancellationToken);
            TimeSpan elapsed = timer.Elapsed;
            cancellationToken.ThrowIfCancellationRequested();
            GD.Print($"Оценка главы {_chapter.Id} заняла {elapsed.TotalSeconds:F1} с.");
            ShowResults(results, elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or Win32Exception
            or InvalidOperationException or OperationCanceledException or TimeoutException or PlatformNotSupportedException)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            GD.PushWarning($"Ошибка оценки главы: {error.Message}");
            _content.Text = error switch
            {
                OperationCanceledException => "Ollama не ответила за 120 секунд. Ответы сохранены до конца прохождения.",
                JsonException => "Qwen вернула оценки в неверном формате. Ответы сохранены до конца прохождения.",
                _ => $"Не удалось оценить главу. {error.Message}"
            };
            _action.Text = "Повторить оценку";
            _action.Disabled = false;
            _restart.Show();
        }
    }

    private void ShowResults(IReadOnlyDictionary<string, Evaluation> results, TimeSpan elapsed)
    {
        var content = new StringBuilder();
        content.AppendLine($"Время оценки главы — {elapsed.TotalSeconds:F1} с.");
        content.AppendLine();
        for (int index = 0; index < _answers.Count; index++)
        {
            Answer answer = _answers[index];
            Evaluation result = results[answer.QuestionId];
            content.AppendLine($"Вопрос {index + 1}. {answer.Question}");
            content.AppendLine("Ваш ответ");
            content.AppendLine(answer.AnswerText);
            content.AppendLine();
            content.AppendLine($"Ясность — {result.Clarity}");
            content.AppendLine($"Стратегия — {result.Strategy}");
            foreach (var (key, label) in ChapterEvaluator.ScoreLabels)
                content.AppendLine($"{label} — {result.Scores[key]} / 4");
            content.AppendLine();
        }

        _response.Clear();
        ShowScreen(Screen.Results, "Результаты", content.ToString().TrimEnd(), "Начать заново");
    }
}

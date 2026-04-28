using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Text.Encodings.Web;

namespace Practice3HttpMonitoring
{
    public partial class MainWindow : Window
    {
        private HttpListener? _listener;
        private CancellationTokenSource? _serverCancellationTokenSource;

        private readonly HttpClient _httpClient = new HttpClient();

        private readonly ObservableCollection<RequestLogEntry> _logs = new ObservableCollection<RequestLogEntry>();
        public ObservableCollection<LoadPoint> LoadPoints { get; } = new ObservableCollection<LoadPoint>();

        private ICollectionView? _logsView;

        private readonly ConcurrentDictionary<Guid, string> _messages = new ConcurrentDictionary<Guid, string>();
        private readonly ConcurrentDictionary<string, int> _requestsByMinute = new ConcurrentDictionary<string, int>();

        private readonly Stopwatch _uptimeStopwatch = new Stopwatch();
        private readonly DispatcherTimer _timer = new DispatcherTimer();

        private readonly object _statsLock = new object();

        private int _totalRequests;
        private int _getRequests;
        private int _postRequests;
        private long _totalProcessingTimeMs;

        private const string LogsFileName = "logs.txt";

        public MainWindow()
        {
            InitializeComponent();

            DataContext = this;

            _logsView = CollectionViewSource.GetDefaultView(_logs);
            _logsView.Filter = FilterLogs;
            LogsDataGrid.ItemsSource = _logsView;

            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        private async void StartServerButton_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(PortTextBox.Text.Trim(), out int port))
            {
                MessageBox.Show("Введите корректный порт.");
                return;
            }

            if (port < 1 || port > 65535)
            {
                MessageBox.Show("Порт должен быть от 1 до 65535.");
                return;
            }

            try
            {
                _serverCancellationTokenSource = new CancellationTokenSource();

                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();

                _uptimeStopwatch.Restart();

                StartServerButton.IsEnabled = false;
                StopServerButton.IsEnabled = true;
                PortTextBox.IsEnabled = false;

                ServerStatusTextBlock.Text = $"Сервер запущен: http://localhost:{port}/";
                ClientUrlTextBox.Text = $"http://localhost:{port}/";

                AddTextLog($"Сервер запущен на порту {port}");

                await Task.Run(() => ListenLoopAsync(_serverCancellationTokenSource.Token));
            }
            catch (HttpListenerException ex)
            {
                MessageBox.Show(
                    "Ошибка запуска сервера.\n\n" +
                    "Возможная причина: порт занят или недостаточно прав.\n\n" +
                    ex.Message);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка запуска сервера: " + ex.Message);
            }
        }

        private void StopServerButton_Click(object sender, RoutedEventArgs e)
        {
            StopServer();
        }

        private void StopServer()
        {
            try
            {
                _serverCancellationTokenSource?.Cancel();

                if (_listener != null && _listener.IsListening)
                {
                    _listener.Stop();
                    _listener.Close();
                }

                _uptimeStopwatch.Stop();

                StartServerButton.IsEnabled = true;
                StopServerButton.IsEnabled = false;
                PortTextBox.IsEnabled = true;

                ServerStatusTextBlock.Text = "Сервер остановлен";

                AddTextLog("Сервер остановлен");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка остановки сервера: " + ex.Message);
            }
        }

        private async Task ListenLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                try
                {
                    HttpListenerContext context = await _listener.GetContextAsync();

                    _ = Task.Run(() => ProcessRequestAsync(context), cancellationToken);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task ProcessRequestAsync(HttpListenerContext context)
        {
            Stopwatch requestStopwatch = Stopwatch.StartNew();

            string method = context.Request.HttpMethod;
            string url = context.Request.Url?.ToString() ?? "";
            string body = "";
            int statusCode = 200;
            string responseText = "";

            try
            {
                using StreamReader reader = new StreamReader(
                    context.Request.InputStream,
                    context.Request.ContentEncoding);

                body = await reader.ReadToEndAsync();

                if (method == "GET")
                {
                    responseText = BuildServerInfoResponse();
                }
                else if (method == "POST")
                {
                    responseText = ProcessPostRequest(body);
                }
                else
                {
                    statusCode = 405;
                    responseText = JsonSerializer.Serialize(new
                    {
                        error = "Метод не поддерживается"
                    });
                }
            }
            catch (Exception ex)
            {
                statusCode = 500;
                responseText = JsonSerializer.Serialize(new
                {
                    error = ex.Message
                });
            }

            requestStopwatch.Stop();

            byte[] buffer = Encoding.UTF8.GetBytes(responseText);

            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength64 = buffer.Length;

            await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            context.Response.OutputStream.Close();

            UpdateStatistics(method, requestStopwatch.ElapsedMilliseconds);

            string headers = GetHeadersAsString(context.Request);

            RequestLogEntry logEntry = new RequestLogEntry
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Method = method,
                Url = url,
                Headers = headers,
                Body = body,
                StatusCode = statusCode,
                Response = responseText,
                ProcessingTimeMs = requestStopwatch.ElapsedMilliseconds
            };

            Dispatcher.Invoke(() =>
            {
                _logs.Add(logEntry);
                _logsView?.Refresh();

                AddTextLog(
                    $"[{logEntry.Time}] {method} {url}\n" +
                    $"Статус: {statusCode}, время: {logEntry.ProcessingTimeMs} мс\n" +
                    $"Заголовки:\n{headers}\n" +
                    $"Тело запроса:\n{body}\n" +
                    $"Ответ:\n{responseText}\n");
            });

            SaveLogToFile(logEntry);
        }

        private string BuildServerInfoResponse()
        {
            lock (_statsLock)
            {
                double averageTime = _totalRequests == 0
                    ? 0
                    : (double)_totalProcessingTimeMs / _totalRequests;

                return JsonSerializer.Serialize(new
                {
                    serverStatus = "running",
                    totalRequests = _totalRequests,
                    getRequests = _getRequests,
                    postRequests = _postRequests,
                    averageProcessingTimeMs = Math.Round(averageTime, 2),
                    uptime = _uptimeStopwatch.Elapsed.ToString(@"hh\:mm\:ss"),
                    savedMessages = _messages.Count
                }, new JsonSerializerOptions
                {
                    WriteIndented = true
                });
            }
        }

        private string ProcessPostRequest(string body)
        {
            string messageText = body;

            try
            {
                using JsonDocument document = JsonDocument.Parse(body);

                if (document.RootElement.TryGetProperty("message", out JsonElement messageElement))
                {
                    messageText = messageElement.GetString() ?? "";
                }
            }
            catch
            {
                messageText = body;
            }

            Guid id = Guid.NewGuid();

            _messages.TryAdd(id, messageText);

            return JsonSerializer.Serialize(new
            {
                id = id,
                status = "ok",
                savedText = messageText
            }, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
        }

        private void UpdateStatistics(string method, long processingTimeMs)
        {
            lock (_statsLock)
            {
                _totalRequests++;
                _totalProcessingTimeMs += processingTimeMs;

                if (method == "GET")
                {
                    _getRequests++;
                }
                else if (method == "POST")
                {
                    _postRequests++;
                }

                string minute = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                _requestsByMinute.AddOrUpdate(
                    minute,
                    1,
                    (_, oldValue) => oldValue + 1);
            }

            Dispatcher.Invoke(UpdateStatisticsOnUi);
        }

        private void UpdateStatisticsOnUi()
        {
            lock (_statsLock)
            {
                double averageTime = _totalRequests == 0
                    ? 0
                    : (double)_totalProcessingTimeMs / _totalRequests;

                TotalRequestsTextBlock.Text = _totalRequests.ToString();
                GetRequestsTextBlock.Text = _getRequests.ToString();
                PostRequestsTextBlock.Text = _postRequests.ToString();
                AverageTimeTextBlock.Text = $"{averageTime:F2} мс";
                MessagesCountTextBlock.Text = _messages.Count.ToString();

                LoadPoints.Clear();

                foreach (var item in _requestsByMinute)
                {
                    LoadPoints.Add(new LoadPoint
                    {
                        Minute = item.Key,
                        Count = item.Value
                    });
                }
            }
        }

        private async void SendRequestButton_Click(object sender, RoutedEventArgs e)
        {
            string url = ClientUrlTextBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show("Введите URL.");
                return;
            }

            string method = GetComboBoxText(MethodComboBox);
            string body = RequestBodyTextBox.Text;

            try
            {
                HttpResponseMessage response;

                Stopwatch stopwatch = Stopwatch.StartNew();

                if (method == "GET")
                {
                    response = await _httpClient.GetAsync(url);
                }
                else
                {
                    StringContent content = new StringContent(
                        body,
                        Encoding.UTF8,
                        "application/json");

                    response = await _httpClient.PostAsync(url, content);
                }

                stopwatch.Stop();

                string responseBody = await response.Content.ReadAsStringAsync();

                ResponseTextBox.Text =
                    $"Статус: {(int)response.StatusCode} {response.StatusCode}\n" +
                    $"Время: {stopwatch.ElapsedMilliseconds} мс\n\n" +
                    responseBody;

                AddTextLog(
                    $"Исходящий запрос клиента: {method} {url}\n" +
                    $"Статус ответа: {(int)response.StatusCode}\n" +
                    $"Ответ:\n{responseBody}\n");
            }
            catch (Exception ex)
            {
                ResponseTextBox.Text = "Ошибка отправки запроса: " + ex.Message;
            }
        }

        private bool FilterLogs(object obj)
        {
            if (obj is not RequestLogEntry log)
            {
                return false;
            }

            string selectedMethod = GetComboBoxText(FilterMethodComboBox);
            string selectedStatus = GetComboBoxText(FilterStatusComboBox);

            bool methodMatches = selectedMethod == "Все" || log.Method == selectedMethod;
            bool statusMatches = selectedStatus == "Все" || log.StatusCode.ToString() == selectedStatus;

            return methodMatches && statusMatches;
        }

        private void FilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _logsView?.Refresh();
        }

        private string GetComboBoxText(ComboBox comboBox)
        {
            if (comboBox.SelectedItem is ComboBoxItem item)
            {
                return item.Content.ToString() ?? "";
            }

            return "";
        }

        private string GetHeadersAsString(HttpListenerRequest request)
        {
            StringBuilder builder = new StringBuilder();

            foreach (string key in request.Headers.AllKeys)
            {
                builder.AppendLine($"{key}: {request.Headers[key]}");
            }

            return builder.ToString();
        }

        private void AddTextLog(string text)
        {
            LogTextBox.AppendText(text + Environment.NewLine);
            LogTextBox.AppendText(new string('-', 80) + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        }

        private void SaveLogToFile(RequestLogEntry logEntry)
        {
            try
            {
                string text =
                    $"[{logEntry.Time}] {logEntry.Method} {logEntry.Url}\n" +
                    $"Status: {logEntry.StatusCode}\n" +
                    $"Processing time: {logEntry.ProcessingTimeMs} ms\n" +
                    $"Headers:\n{logEntry.Headers}\n" +
                    $"Body:\n{logEntry.Body}\n" +
                    $"Response:\n{logEntry.Response}\n" +
                    new string('-', 80) +
                    "\n";

                File.AppendAllText(LogsFileName, text, Encoding.UTF8);
            }
            catch
            {
                // Если файл временно недоступен, приложение не падает.
            }
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (_uptimeStopwatch.IsRunning)
            {
                UptimeTextBlock.Text = _uptimeStopwatch.Elapsed.ToString(@"hh\:mm\:ss");
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            StopServer();
            _httpClient.Dispose();
            base.OnClosing(e);
        }
    }

    public class RequestLogEntry
    {
        public string Time { get; set; } = "";
        public string Method { get; set; } = "";
        public string Url { get; set; } = "";
        public string Headers { get; set; } = "";
        public string Body { get; set; } = "";
        public int StatusCode { get; set; }
        public string Response { get; set; } = "";
        public long ProcessingTimeMs { get; set; }
    }

    public class LoadPoint
    {
        public string Minute { get; set; } = "";
        public int Count { get; set; }
    }
}
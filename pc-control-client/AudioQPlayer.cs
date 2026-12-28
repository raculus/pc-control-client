using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace pc_control_client
{
    public class AudioQueuePlayer
    {
        private readonly MediaPlayer _mediaPlayer = new();
        private readonly Queue<string> _playQueue = new();

        public AudioQueuePlayer()
        {
            _mediaPlayer.MediaEnded += MediaPlayer_MediaEnded;
        }

        public void PlaySequence(IEnumerable<string> fileNames)
        {
            lock (_playQueue)
            {
                _playQueue.Clear();
                foreach (var name in fileNames)
                {
                    _playQueue.Enqueue(name);
                }
            }

            _ = PlayNextAsync();
        }

        // 볼륨 변경 (0 ~ 100 정수입력 -> 0.0 ~ 1.0 변환)
        public void SetVolume(int volumePercent)
        {
            double volume = Math.Clamp(volumePercent / 100.0, 0.0, 1.0);
            _mediaPlayer.Volume = volume;
        }

        private System.Threading.Tasks.Task PlayNextAsync()
        {
            string? nextFile = null;
            lock (_playQueue)
            {
                if (_playQueue.Count > 0)
                {
                    nextFile = _playQueue.Dequeue();
                }
            }

            if (nextFile != null)
            {
                try
                {
                    // Unpackaged 앱: 실행 파일 기준 Assets\Sounds 경로 사용
                    string filePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", nextFile);
                    if (File.Exists(filePath))
                    {
                        Debug.WriteLine($"[음성 재생 성공] {filePath}");
                        _mediaPlayer.Source = MediaSource.CreateFromUri(new Uri(filePath));
                        _mediaPlayer.Play();
                    }
                    else
                    {
                        SimpleLogger.Log($"[음성 파일 없음] {filePath}");
                        _ = PlayNextAsync();
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[음성 재생 오류] {nextFile}: {ex.Message}");
                    SimpleLogger.LogError($"[음성 재생 오류] {nextFile}", ex);
                    _ = PlayNextAsync();
                }
            }

            return System.Threading.Tasks.Task.CompletedTask;
        }

        private void MediaPlayer_MediaEnded(MediaPlayer sender, object args)
        {
            _ = PlayNextAsync();
        }
    }
}

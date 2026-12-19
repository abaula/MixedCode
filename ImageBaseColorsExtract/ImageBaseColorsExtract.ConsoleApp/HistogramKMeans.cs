using ImageMagick;
using System;
using System.Buffers;
using System.Collections.Generic;

namespace ImageBaseColorsExtract.ConsoleApp
{
    record HistogramMean(MagickColor Color, double Share);

    class HistogramKMeans
    {
        private struct DataPoint<T> where T : struct
        {
            public T R;
            public T G;
            public T B;
            public T A;
        }

        private struct ImgPoint
        {
            public DataPoint<byte> Color;
            public ulong Weight;
            public int Cluster;
        }

        private readonly IReadOnlyDictionary<IMagickColor<byte>, uint> _histogram;

        public HistogramKMeans(IReadOnlyDictionary<IMagickColor<byte>, uint> histogram)
        {
            _histogram = histogram;
        }

        public HistogramMean[] Cluster
        (
            int numberOfClusters,
            int maxTryCount,
            int? seed = null
        )
        {
            // Делаем проверки.
            CheckInputOrThrow
            (
                _histogram,
                numberOfClusters,
                maxTryCount
            );

            // Картинки могут быть большими поэтому выделяем память в куче.
            var count = _histogram.Count;
            var rentedImgPoints = ArrayPool<ImgPoint>.Shared.Rent(count);
            var rentedImgPointClusters = ArrayPool<int>.Shared.Rent(count);
            // ArrayPool<T>.Shared.Rent(...) возвращает не точное кол-во, а больше
            // (обычно степень двойки: 16, 32, 64, 1024 и т.д.).
            // Урезаем до нужного кол-ва.
            var imgPoints = rentedImgPoints.AsSpan(0, count);
            var imgPointClusters = rentedImgPointClusters.AsSpan(0, count);
            // Либо гарантируем, что полученный массив будет полностью инициализирован
            // правильными значениями, либо очищаем перед использованием.
            // imgPoints.Clear();
            // imgPointClusters.Clear();

            try
            {
                // Инициализируем данные всех точек картинки.
                InitializeImgPoints(imgPoints);
                // Инициализируем данные кластеров для каждой точки картинки.
                InitClustering(imgPoints, imgPointClusters, numberOfClusters, seed);

                // Создаём данные means для каждого кластера.
                Span<DataPoint<double>> means = stackalloc DataPoint<double>[numberOfClusters];

                var changed = true;
                var success = true;
                var counter = 0;

                while (changed && success && counter < maxTryCount)
                {
                    ++counter;
                    success = UpdateMeans(imgPoints, means);
                    changed = UpdateClustering(imgPoints, means, imgPointClusters);
                }

                Span<double> clusterShare = stackalloc double[numberOfClusters];
                UpdateClusterShare(clusterShare, imgPoints);

                var centers = new HistogramMean[numberOfClusters];
                for (var i = 0; i < numberOfClusters; i++)
                {
                    centers[i] = new HistogramMean
                    (
                        new MagickColor
                        (
                            ToByte(means[i].R),
                            ToByte(means[i].G),
                            ToByte(means[i].B),
                            ToByte(means[i].A)
                        ),
                        clusterShare[i]
                    );
                }
                return centers;
            }
            finally
            {
                ArrayPool<ImgPoint>.Shared.Return(rentedImgPoints);
                ArrayPool<int>.Shared.Return(rentedImgPointClusters);
            }
        }

        private static bool UpdateMeans
        (
            ReadOnlySpan<ImgPoint> imgPoints,
            Span<DataPoint<double>> means
        )
        {
            var numClusters = means.Length;
            Span<ulong> clusterWeights = stackalloc ulong[numClusters];

            for (var i = 0; i < imgPoints.Length; i++)
            {
                var cluster = imgPoints[i].Cluster;
                clusterWeights[cluster] += imgPoints[i].Weight;
            }

            // Если хотя бы один из кластеров не содержит данных, возвращаем false.
            for (var k = 0; k < numClusters; k++)
            {
                if (clusterWeights[k] == 0)
                    return false;
            }

            // Zero means.
            means.Clear();

            // accumulate sum
            for (var i = 0; i < imgPoints.Length; i++)
            {
                var point = imgPoints[i];
                var cluster = point.Cluster;
                var weight = point.Weight;
                var color = point.Color;
                means[cluster].R += color.R * weight;
                means[cluster].G += color.G * weight;
                means[cluster].B += color.B * weight;
                means[cluster].A += color.A * weight;
            }

            // calculate mean value
            for (var k = 0; k < means.Length; k++)
            {
                var clusterWeight = clusterWeights[k];
                means[k].R /= clusterWeight;
                means[k].G /= clusterWeight;
                means[k].B /= clusterWeight;
                means[k].A /= clusterWeight;
            }

            return true;
        }

        private static bool UpdateClustering
        (
            Span<ImgPoint> imgPoints,
            ReadOnlySpan<DataPoint<double>> means,
            Span<int> imgPointClusters
        )
        {
            var numClusters = means.Length;
            var changed = false;
            Span<int> newClusterCounts = stackalloc int[numClusters];

            for (var i = 0; i < imgPoints.Length; i++)
            {
                var imgPoint = imgPoints[i];
                var newClusterId = GetNearestClusterIndex(imgPoint.Color, means);
                // Запоминаем новые кластера для каждой точки картинки.
                imgPointClusters[i] = newClusterId;
                newClusterCounts[newClusterId]++;

                if (newClusterId != imgPoint.Cluster)
                    changed = true;
            }

            // Если не было изменений, возвращаем false.
            if (changed == false)
                return false;

            // Если хотя бы один из кластеров не содержит данных, возвращаем false.
            foreach (var clusterCount in newClusterCounts)
            {
                if (clusterCount == 0)
                    return false;
            }

            // Записываем новые значения кластеров для каждой точки картинки.
            for (var i = 0; i < imgPoints.Length; i++)
                imgPoints[i].Cluster = imgPointClusters[i];

            return true; // no zero-counts and at least one change
        }

        private static int GetNearestClusterIndex
        (
            DataPoint<byte> point,
            ReadOnlySpan<DataPoint<double>> means
        )
        {
            var minClusterIndex = 0;
            var minDistanceSquared = double.MaxValue;

            for (var i = 0; i < means.Length; i++)
            {
                var dR = point.R - means[i].R;
                var dG = point.G - means[i].G;
                var dB = point.B - means[i].B;
                var dA = point.A - means[i].A;
                var distanceSquared = dR * dR + dG * dG + dB * dB + dA * dA;

                if (distanceSquared < minDistanceSquared)
                {
                    minClusterIndex = i;
                    minDistanceSquared = distanceSquared;
                }
            }

            return minClusterIndex;
        }

        private static void InitClustering(
            Span<ImgPoint> imgPoints,
            Span<int> imgPointClusters,
            int numClusters,
            int? seed = null)
        {
            var random = seed == null ? Random.Shared : new Random(seed.Value);
            var count = imgPointClusters.Length;

            // 1. Равномерно распределяем индексы кластеров по кругу: 0, 1, ..., K-1, 0, 1...
            for (var i = 0; i < count; i++)
                imgPointClusters[i] = i % numClusters;

            // 2. Перемешиваем кластеры
            random.Shuffle(imgPointClusters);

            // 3. Инициализируем значения Cluster
            for (var i = 0; i < count; i++)
                imgPoints[i].Cluster = imgPointClusters[i];
        }

        private void InitializeImgPoints
        (
            Span<ImgPoint> imgPoints
        )
        {
            var i = 0;

            foreach (var (color, weight) in _histogram)
            {
                imgPoints[i].Color.R = color.R;
                imgPoints[i].Color.G = color.G;
                imgPoints[i].Color.B = color.B;
                imgPoints[i].Color.A = color.A;
                imgPoints[i].Weight = weight;
                i++;
            }
        }

        private static void UpdateClusterShare
        (
            Span<double> clusterShare,
            ReadOnlySpan<ImgPoint> imgPoints
        )
        {
            clusterShare.Clear();
            ulong totalWeight = 0;

            foreach (var item in imgPoints)
            {
                clusterShare[item.Cluster] += item.Weight;
                totalWeight += item.Weight;
            }

            if (totalWeight == 0)
                return;

            var invTotalWeight = 1.0 / totalWeight;
            for (var i = 0; i < clusterShare.Length; i++)
                clusterShare[i] *= invTotalWeight;
        }

        private static void CheckInputOrThrow
        (
            IReadOnlyDictionary<IMagickColor<byte>, uint> histogram,
            int numberOfClusters,
            int maxTryCount
        )
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(histogram.Count, 0);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(numberOfClusters, histogram.Count);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(numberOfClusters, 0);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(numberOfClusters, 255);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxTryCount, 0);
        }

        private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);
    }
}

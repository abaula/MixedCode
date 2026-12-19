using ImageMagick;
using System;
using System.Buffers;
using System.Collections.Generic;

namespace ImageBaseColorsExtract.ConsoleApp
{
    struct DataPoint<T>
        where T : struct
    {
        public T R;
        public T G;
        public T B;
        public T A;
    }

    struct ImgPoint
    {
        public DataPoint<byte> Color;
        public uint Weight;
        public int Cluster;
    }

    class HistogramKMeans
    {
        private readonly IReadOnlyDictionary<IMagickColor<byte>, uint> _histogram;

        public HistogramKMeans(IReadOnlyDictionary<IMagickColor<byte>, uint> histogram)
        {
            _histogram = histogram;
        }

        public (MagickColor, double)[] Cluster
        (
            int numberOfClusters,
            int maxTryCount,
            int? seed = null
        )
        {
            if (numberOfClusters <= 0)
                throw new ArgumentOutOfRangeException(nameof(numberOfClusters));

            if (_histogram.Count == 0)
                return Array.Empty<(MagickColor, double)>();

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
                InitClustering(imgPoints, numberOfClusters, seed);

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

                var centers = new (MagickColor, double)[numberOfClusters];
                for (var i = 0; i < numberOfClusters; i++)
                {
                    var r = Convert.ToByte(means[i].R);
                    var g = Convert.ToByte(means[i].G);
                    var b = Convert.ToByte(means[i].B);
                    var a = Convert.ToByte(means[i].A);
                    centers[i] =(
                        new MagickColor(r, g, b, a),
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
            Span<uint> clusterWeights = stackalloc uint[numClusters];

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
            int numClusters,
            int? seed = null)
        {
            var random = seed == null ? Random.Shared : new Random(seed.Value);
            var count = imgPoints.Length;
            var rentedClusters = ArrayPool<int>.Shared.Rent(count);
            // ArrayPool<T>.Shared.Rent(...) возвращает не точное кол-во, а больше
            // (обычно степень двойки: 16, 32, 64, 1024 и т.д.).
            // Урезаем до нужного кол-ва.
            var clusters = rentedClusters.AsSpan(0, count);
            // Либо гарантируем, что полученный массив будет полностью инициализирован
            // правильными значениями, либо очищаем перед использованием.
            // clusters.Clear();

            try
            {
                // 1. Равномерно распределяем индексы кластеров по кругу: 0, 1, ..., K-1, 0, 1...
                for (var i = 0; i < count; i++)
                    clusters[i] = i % numClusters;

                // 2. Перемешиваем кластеры
                random.Shuffle(clusters);

                // 3. Инициализируем значения Cluster
                for (var i = 0; i < count; i++)
                    imgPoints[i].Cluster = clusters[i];
            }
            finally
            {
                ArrayPool<int>.Shared.Return(rentedClusters);
            }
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
    }
}

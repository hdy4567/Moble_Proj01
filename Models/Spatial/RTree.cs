using System;
using System.Collections.Generic;
using Moble_Proj01.Models;

namespace Moble_Proj01.Models.Spatial
{
    /// <summary>
    /// 위도/경도 2차원 사각형 경계 영역 구조체
    /// </summary>
    public readonly struct GeoRect
    {
        public double MinLat { get; }
        public double MaxLat { get; }
        public double MinLng { get; }
        public double MaxLng { get; }

        public GeoRect(double minLat, double maxLat, double minLng, double maxLng)
        {
            MinLat = Math.Min(minLat, maxLat);
            MaxLat = Math.Max(minLat, maxLat);
            MinLng = Math.Min(minLng, maxLng);
            MaxLng = Math.Max(minLng, maxLng);
        }

        public bool Contains(double lat, double lng)
        {
            return lat >= MinLat && lat <= MaxLat && lng >= MinLng && lng <= MaxLng;
        }

        public bool Intersects(GeoRect other)
        {
            return !(MinLat > other.MaxLat || MaxLat < other.MinLat ||
                     MinLng > other.MaxLng || MaxLng < other.MinLng);
        }
    }

    /// <summary>
    /// 항공기 고속 충돌 감지 및 가시 영역 쿼리를 위한 Quad/R-Tree 노드
    /// </summary>
    public class RTreeNode
    {
        private const int MaxCapacity = 4;
        public GeoRect Boundary { get; }
        public List<FlightDto> Flights { get; } = new List<FlightDto>();
        public List<RTreeNode> Children { get; } = new List<RTreeNode>();
        public bool IsLeaf => Children.Count == 0;

        public RTreeNode(GeoRect boundary)
        {
            Boundary = boundary;
        }

        public void Insert(FlightDto flight)
        {
            if (!Boundary.Contains(flight.Latitude, flight.Longitude))
                return;

            if (IsLeaf)
            {
                Flights.Add(flight);
                if (Flights.Count > MaxCapacity)
                {
                    Split();
                }
            }
            else
            {
                foreach (var child in Children)
                {
                    if (child.Boundary.Contains(flight.Latitude, flight.Longitude))
                    {
                        child.Insert(flight);
                        break;
                    }
                }
            }
        }

        private void Split()
        {
            double midLat = (Boundary.MinLat + Boundary.MaxLat) / 2.0;
            double midLng = (Boundary.MinLng + Boundary.MaxLng) / 2.0;

            Children.Add(new RTreeNode(new GeoRect(midLat, Boundary.MaxLat, Boundary.MinLng, midLng))); // NW
            Children.Add(new RTreeNode(new GeoRect(midLat, Boundary.MaxLat, midLng, Boundary.MaxLng))); // NE
            Children.Add(new RTreeNode(new GeoRect(Boundary.MinLat, midLat, Boundary.MinLng, midLng))); // SW
            Children.Add(new RTreeNode(new GeoRect(Boundary.MinLat, midLat, midLng, Boundary.MaxLng))); // SE

            foreach (var flight in Flights)
            {
                foreach (var child in Children)
                {
                    if (child.Boundary.Contains(flight.Latitude, flight.Longitude))
                    {
                        child.Insert(flight);
                        break;
                    }
                }
            }
            Flights.Clear();
        }

        public void Query(GeoRect searchArea, List<FlightDto> results)
        {
            if (!Boundary.Intersects(searchArea))
                return;

            if (IsLeaf)
            {
                foreach (var flight in Flights)
                {
                    if (searchArea.Contains(flight.Latitude, flight.Longitude))
                    {
                        results.Add(flight);
                    }
                }
            }
            else
            {
                foreach (var child in Children)
                {
                    child.Query(searchArea, results);
                }
            }
        }
    }
}


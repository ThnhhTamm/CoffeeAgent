using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CoffeeAgent.Models
{
    [Table("Ban")]
    public class Ban
    {
        [Key]
        public int MaBan { get; set; }

        [Required, StringLength(50)]
        public string TenBan { get; set; } = string.Empty;

        [StringLength(50)]
        public string KhuVuc { get; set; } = "Tầng 1";

        [StringLength(100)]
        public string MaQR { get; set; } = Guid.NewGuid().ToString("N")[..8];

        [StringLength(30)]
        public string TrangThai { get; set; } = "Trong"; // Trong | DangSuDung | ChoThanhToan

        public ICollection<HoaDon> HoaDons { get; set; } = new List<HoaDon>();
    }

    [Table("DanhMuc")]
    public class DanhMuc
    {
        [Key]
        public int MaDanhMuc { get; set; }
        [Required, StringLength(100)]
        public string TenDanhMuc { get; set; } = string.Empty;
        public ICollection<SanPham>? SanPhams { get; set; }
    }

    [Table("SanPham")]
    public class SanPham
    {
        [Key]
        public int MaSanPham { get; set; }
        [Required, StringLength(150)]
        public string TenSanPham { get; set; } = string.Empty;
        public decimal DonGia { get; set; }
        [StringLength(500)]
        public string? MoTa { get; set; }
        [StringLength(255)]
        public string? HinhAnh { get; set; }
        public bool DangBan { get; set; } = true;

        public int MaDanhMuc { get; set; }
        [ForeignKey("MaDanhMuc")]
        public DanhMuc? DanhMuc { get; set; }
    }

    [Table("HoaDon")]
    public class HoaDon
    {
        [Key]
        public int MaHoaDon { get; set; }
        public int MaBan { get; set; }
        [ForeignKey("MaBan")]
        public Ban? Ban { get; set; }

        public DateTime NgayTao { get; set; } = DateTime.Now;
        public decimal TongTien { get; set; } = 0;
        [StringLength(30)]
        public string TrangThai { get; set; } = "DangPhucVu"; // DangPhucVu | DaThanhToan
        public ICollection<ChiTietHoaDon>? ChiTietHoaDons { get; set; }
    }

    [Table("ChiTietHoaDon")]
    public class ChiTietHoaDon
    {
        [Key]
        public int MaChiTiet { get; set; }
        public int MaHoaDon { get; set; }
        [ForeignKey("MaHoaDon")]
        public HoaDon? HoaDon { get; set; }

        public int MaSanPham { get; set; }
        [ForeignKey("MaSanPham")]
        public SanPham? SanPham { get; set; }

        public int SoLuong { get; set; }
        public decimal DonGiaLucDat { get; set; }
        [StringLength(255)]
        public string? GhiChu { get; set; }
        [StringLength(30)]
        public string TrangThaiMon { get; set; } = "ChoPhaChe"; // ChoPhaChe | DaLenMon
    }

    [Table("YeuCauHoTro")]
public class YeuCauHoTro
{
    [Key]
    public int MaYeuCau { get; set; }

    public int MaBan { get; set; }

    [ForeignKey("MaBan")]
    public Ban? Ban { get; set; }

    [StringLength(50)]
    public string LoaiYeuCau { get; set; } = string.Empty;

    // TEXT: Lưu nội dung yêu cầu, JSON đơn nháp và lịch sử hội thoại AI.
    // Không giới hạn 255 ký tự.
    [Column(TypeName = "text")]
    public string? NoiDung { get; set; }

    public DateTime ThoiGianTao { get; set; } = DateTime.Now;

    [StringLength(30)]
    public string TrangThai { get; set; } = "ChoXuLy";
}

    [Table("TaiKhoan")]
    public class TaiKhoan
    {
        [Key]
        public int MaTaiKhoan { get; set; }
        [Required, StringLength(50)]
        public string TenDangNhap { get; set; } = string.Empty;
        [Required, StringLength(255)]
        public string MatKhau { get; set; } = string.Empty;
        [StringLength(100)]
        public string HoTen { get; set; } = string.Empty;
        [StringLength(30)]
        public string VaiTro { get; set; } = "ThuNgan"; // Admin | ThuNgan
    }
}
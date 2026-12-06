import type { HomeScene } from './types'

/** 开发模式（npm run dev，没有宿主）里的首页场景卡片：从服务端内置模板挑的几条（server/app/services/home_scene_templates.py） */
export const mockHomeScenes: HomeScene[] = [
  {
    "id": "hs_weekly_report",
    "category": "office",
    "kind": "skill",
    "icon": "doc",
    "tone": "indigo",
    "title": "写周报",
    "description": "把这周做的事整理成周报，结论在前、用数字说话",
    "prompt": "帮我写本周周报：这周主要做了[列几件事]，遇到的问题[有就写]，下周计划[列几件事]。按「完成 / 问题 / 下周计划」三段写，结论放前面，控制在一页。",
    "needs": "本周要点",
    "i18n": {
      "vi": {
        "title": "Viết báo cáo tuần",
        "description": "Sắp xếp việc trong tuần thành báo cáo, kết luận trước, nói bằng số liệu",
        "prompt": "Viết giúp tôi báo cáo tuần này: tuần này chủ yếu đã làm [liệt kê vài việc], vấn đề gặp phải [nếu có], kế hoạch tuần sau [liệt kê vài việc]. Chia ba phần «Đã xong / Vấn đề / Kế hoạch tuần sau», kết luận đặt trước, gói gọn trong một trang.",
        "needs": "Điểm chính trong tuần"
      },
      "en": {
        "title": "Write a weekly report",
        "description": "Turn this week's work into a report: conclusions first, backed by numbers",
        "prompt": "Write my weekly report: this week I mainly [list a few things], problems I ran into [if any], next week's plan [list a few things]. Use three sections, Done / Issues / Next week, put conclusions first and keep it to one page.",
        "needs": "This week's highlights"
      }
    },
    "quick": true,
    "is_new": false,
    "department_users": 9
  },
  {
    "id": "hs_excel_insight",
    "category": "office",
    "kind": "expert",
    "expert_id": "report",
    "icon": "chart",
    "tone": "teal",
    "title": "分析表格并出图",
    "description": "找出数据里的变化和异常，配好图表，结论写在最上面",
    "prompt": "分析这份表格：按[月份 / 车间]汇总，找出变化最大的三项和异常值，配一张合适的图表，结论写在最上面。",
    "needs": "Excel 文件",
    "i18n": {
      "vi": {
        "title": "Phân tích bảng và vẽ biểu đồ",
        "description": "Tìm thay đổi và điểm bất thường trong dữ liệu, kèm biểu đồ, kết luận ở đầu",
        "prompt": "Phân tích bảng này: tổng hợp theo [tháng / xưởng], tìm ba mục thay đổi nhiều nhất và các giá trị bất thường, kèm một biểu đồ phù hợp, kết luận viết ở trên cùng.",
        "needs": "File Excel"
      },
      "en": {
        "title": "Analyze a sheet and chart it",
        "description": "Find the changes and outliers in the data, add a chart, conclusion on top",
        "prompt": "Analyze this spreadsheet: summarize by [month / workshop], find the three biggest changes and any outliers, add a suitable chart, and put the conclusion at the top.",
        "needs": "Excel file"
      }
    },
    "quick": true,
    "is_new": false,
    "department_users": 12
  },
  {
    "id": "hs_outline_to_ppt",
    "category": "office",
    "kind": "skill",
    "icon": "slides",
    "tone": "indigo",
    "title": "大纲变成 PPT",
    "description": "给要点，出一份能直接讲的幻灯片",
    "prompt": "把这些要点做成[10]页左右的汇报 PPT：[粘贴要点]。风格简洁，每页一个结论，最后一页写下一步。",
    "needs": "要点或文档",
    "i18n": {
      "vi": {
        "title": "Biến dàn ý thành PPT",
        "description": "Đưa ý chính, nhận bộ slide có thể trình bày ngay",
        "prompt": "Làm các ý chính này thành PPT báo cáo khoảng [10] trang: [dán ý chính]. Phong cách gọn gàng, mỗi trang một kết luận, trang cuối ghi bước tiếp theo.",
        "needs": "Ý chính hoặc tài liệu"
      },
      "en": {
        "title": "Turn an outline into slides",
        "description": "Give the key points, get a deck you can present",
        "prompt": "Turn these points into a report deck of about [10] slides: [paste the points]. Clean style, one conclusion per slide, and a final slide with next steps.",
        "needs": "Points or a document"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_meeting_minutes",
    "category": "office",
    "kind": "skill",
    "icon": "list",
    "tone": "amber",
    "title": "会议记录整理成纪要",
    "description": "分开列出要点、决议和待办（负责人 + 截止日期）",
    "prompt": "把我粘贴的会议记录整理成一份 Word 会议纪要：会议主题、参会人、讨论要点、决议事项、待办（负责人 + 截止日期）分开列，语气正式。[粘贴会议记录]",
    "needs": "会议记录",
    "i18n": {
      "vi": {
        "title": "Soạn biên bản cuộc họp",
        "description": "Tách riêng nội dung chính, quyết định và việc cần làm (người phụ trách + hạn)",
        "prompt": "Sắp xếp ghi chép cuộc họp tôi dán vào thành biên bản Word: chủ đề, người tham dự, nội dung thảo luận, quyết định, việc cần làm (người phụ trách + hạn chót) tách riêng, văn phong trang trọng. [dán ghi chép cuộc họp]",
        "needs": "Ghi chép cuộc họp"
      },
      "en": {
        "title": "Turn notes into minutes",
        "description": "Separate key points, decisions and action items (owner + due date)",
        "prompt": "Turn the meeting notes I paste into formal Word meeting minutes: topic, attendees, discussion points, decisions, and action items (owner + due date) as separate sections. [paste the notes]",
        "needs": "Meeting notes"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_rewrite_tone",
    "category": "write",
    "kind": "prompt",
    "icon": "pen",
    "tone": "indigo",
    "title": "按公司口吻改写",
    "description": "改成正式、能直接对外发的稿子，保留数据",
    "prompt": "用公司对外的正式口吻改写这段文字：[粘贴原稿]。保留所有数据，去掉口语，控制在[300]字以内。",
    "needs": "原稿",
    "i18n": {
      "vi": {
        "title": "Viết lại theo giọng công ty",
        "description": "Chuyển thành bản trang trọng, gửi ra ngoài được, giữ nguyên số liệu",
        "prompt": "Viết lại đoạn này theo giọng văn trang trọng của công ty: [dán bản gốc]. Giữ nguyên mọi số liệu, bỏ văn nói, không quá [300] chữ.",
        "needs": "Bản gốc"
      },
      "en": {
        "title": "Rewrite in the company voice",
        "description": "Make it formal and ready to send out, keeping every figure",
        "prompt": "Rewrite this text in our formal company voice: [paste the draft]. Keep all figures, remove casual phrasing, and stay within [300] words.",
        "needs": "Draft"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_official_notice",
    "category": "write",
    "kind": "prompt",
    "icon": "doc",
    "tone": "teal",
    "title": "写通知 / 公文",
    "description": "给事由和时间，出规范格式的通知",
    "prompt": "写一份通知：事由[事由]，时间[日期]，范围[部门]，需要大家[做什么]。按公司公文格式，语气正式、简洁。",
    "needs": "事由、时间",
    "i18n": {
      "vi": {
        "title": "Viết thông báo / công văn",
        "description": "Đưa lý do và thời gian, nhận thông báo đúng thể thức",
        "prompt": "Viết một thông báo: lý do [lý do], thời gian [ngày], phạm vi [bộ phận], mọi người cần [làm gì]. Theo thể thức công văn của công ty, trang trọng, ngắn gọn.",
        "needs": "Lý do, thời gian"
      },
      "en": {
        "title": "Write a notice",
        "description": "Give the reason and date, get a properly formatted notice",
        "prompt": "Write a notice: reason [reason], date [date], applies to [department], everyone needs to [what to do]. Use the company's official format, formal and concise.",
        "needs": "Reason, date"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_event_poster",
    "category": "design",
    "kind": "skill",
    "icon": "image",
    "tone": "rose",
    "title": "活动海报",
    "description": "给主题和文案，出一张能直接用的海报",
    "prompt": "生成图片：做一张[活动名]海报，主题[一句话]，主色用[品牌色]，放上活动时间和地点[时间地点]，尺寸[1080×1920]。",
    "needs": "主题、文案",
    "i18n": {
      "vi": {
        "title": "Poster sự kiện",
        "description": "Đưa chủ đề và nội dung, nhận poster dùng được ngay",
        "prompt": "Tạo ảnh: làm poster [tên sự kiện], chủ đề [một câu], màu chính [màu thương hiệu], ghi thời gian và địa điểm [thời gian, địa điểm], kích thước [1080×1920].",
        "needs": "Chủ đề, nội dung"
      },
      "en": {
        "title": "Event poster",
        "description": "Give a theme and copy, get a ready-to-use poster",
        "prompt": "Generate an image: an [event name] poster, theme [one line], main colour [brand colour], with the date and venue [date, venue], size [1080×1920].",
        "needs": "Theme, copy"
      }
    },
    "quick": false,
    "is_new": true,
    "department_users": 0
  },
  {
    "id": "hs_swap_background",
    "category": "design",
    "kind": "skill",
    "icon": "image",
    "tone": "teal",
    "title": "改图换背景",
    "description": "去背景、换场景，保留产品细节",
    "prompt": "把这张产品图换成[纯白 / 户外场景]背景，光线自然，保留产品细节。",
    "needs": "图片",
    "i18n": {
      "vi": {
        "title": "Đổi nền ảnh",
        "description": "Xóa nền, đổi bối cảnh, giữ chi tiết sản phẩm",
        "prompt": "Đổi nền ảnh sản phẩm này thành [trắng trơn / ngoài trời], ánh sáng tự nhiên, giữ chi tiết sản phẩm.",
        "needs": "Ảnh"
      },
      "en": {
        "title": "Change the background",
        "description": "Remove or replace the background, keep product detail",
        "prompt": "Change the background of this product photo to [plain white / outdoor scene], with natural lighting and the product detail kept.",
        "needs": "Image"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_listing_title",
    "category": "shop",
    "kind": "prompt",
    "icon": "cart",
    "tone": "amber",
    "title": "商品标题和卖点",
    "description": "按平台规则写标题和五条卖点",
    "prompt": "为这款产品写[淘宝 / 亚马逊]标题和 5 条卖点：[粘贴产品参数]。突出[核心卖点]，符合平台规则，带上常用搜索词。",
    "needs": "产品参数",
    "i18n": {
      "vi": {
        "title": "Tiêu đề và điểm bán hàng",
        "description": "Viết tiêu đề và năm điểm nổi bật theo quy tắc sàn",
        "prompt": "Viết tiêu đề [Shopee / Amazon] và 5 điểm bán hàng cho sản phẩm này: [dán thông số]. Nhấn mạnh [điểm mạnh chính], đúng quy tắc sàn, có từ khóa tìm kiếm phổ biến.",
        "needs": "Thông số sản phẩm"
      },
      "en": {
        "title": "Listing title and bullets",
        "description": "Write a title and five bullet points to the platform's rules",
        "prompt": "Write an [Amazon / Shopee] title and 5 bullet points for this product: [paste the specs]. Highlight [key selling point], follow the platform rules and include common search terms.",
        "needs": "Product specs"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 5
  },
  {
    "id": "hs_review_analysis",
    "category": "shop",
    "kind": "skill",
    "icon": "chart",
    "tone": "rose",
    "title": "评论分析",
    "description": "差评归类、统计占比，找出最该先改的问题",
    "prompt": "分析这份评论导出：按问题归类差评，统计各类占比，给出最该先改的三件事和改法。",
    "needs": "评论导出表",
    "i18n": {
      "vi": {
        "title": "Phân tích đánh giá",
        "description": "Phân loại đánh giá xấu, thống kê tỷ lệ, tìm vấn đề cần sửa trước",
        "prompt": "Phân tích file xuất đánh giá này: phân loại đánh giá xấu theo vấn đề, thống kê tỷ lệ từng loại, đưa ra ba việc cần sửa trước và cách sửa.",
        "needs": "File xuất đánh giá"
      },
      "en": {
        "title": "Review analysis",
        "description": "Group negative reviews, count shares, find what to fix first",
        "prompt": "Analyze this review export: group the negative reviews by problem, show each group's share, and give the three things to fix first and how.",
        "needs": "Review export"
      }
    },
    "quick": false,
    "is_new": true,
    "department_users": 0
  },
  {
    "id": "hs_cold_email",
    "category": "trade",
    "kind": "prompt",
    "icon": "mail",
    "tone": "indigo",
    "title": "多语开发信",
    "description": "按客户国家和行业写开发信",
    "prompt": "给[国家]的[行业]客户写一封英文开发信，介绍我们的[产品]和优势[优势]，150 词以内，语气专业，再附一版[越南语]。",
    "needs": "客户信息",
    "i18n": {
      "vi": {
        "title": "Thư chào hàng đa ngôn ngữ",
        "description": "Viết thư chào hàng theo quốc gia và ngành của khách",
        "prompt": "Viết thư chào hàng tiếng Anh cho khách hàng ngành [ngành] ở [quốc gia], giới thiệu [sản phẩm] và ưu điểm [ưu điểm], dưới 150 từ, giọng chuyên nghiệp, kèm một bản [tiếng Trung].",
        "needs": "Thông tin khách hàng"
      },
      "en": {
        "title": "Multilingual cold email",
        "description": "Write an outreach email by customer country and industry",
        "prompt": "Write an English cold email to a [industry] customer in [country], introducing our [product] and strengths [strengths], under 150 words, professional, plus a [Vietnamese] version.",
        "needs": "Customer info"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 4
  },
  {
    "id": "hs_proforma",
    "category": "trade",
    "kind": "prompt",
    "icon": "doc",
    "tone": "amber",
    "title": "报价单 / PI",
    "description": "生成报价单和形式发票（Excel）",
    "prompt": "生成一份形式发票 PI（Excel）：客户[名称]，品名[品名]，数量[数量]，单价[单价]，[FOB 港口]，付款方式[30% 预付]，自动算合计。",
    "needs": "品名、数量、价格",
    "i18n": {
      "vi": {
        "title": "Báo giá / PI",
        "description": "Tạo báo giá và hóa đơn chiếu lệ (Excel)",
        "prompt": "Tạo hóa đơn chiếu lệ PI (Excel): khách hàng [tên], hàng hóa [tên hàng], số lượng [số lượng], đơn giá [đơn giá], [FOB cảng], thanh toán [trả trước 30%], tự tính tổng.",
        "needs": "Tên hàng, số lượng, giá"
      },
      "en": {
        "title": "Quotation / PI",
        "description": "Generate a quotation and proforma invoice (Excel)",
        "prompt": "Create a proforma invoice (Excel): customer [name], item [item], quantity [qty], unit price [price], [FOB port], payment [30% deposit], with totals calculated.",
        "needs": "Item, quantity, price"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_attendance",
    "category": "factory",
    "kind": "prompt",
    "icon": "cal",
    "tone": "indigo",
    "title": "汇总本月考勤异常",
    "description": "迟到、早退、缺卡按部门汇总成 Excel",
    "prompt": "读取我指定的考勤导出表，把本月迟到、早退、缺卡的人按部门汇总成一张 Excel：每人一行，列出次数和日期；再单独一页按部门统计，最后告诉我异常最多的三个部门。",
    "needs": "考勤导出表",
    "i18n": {
      "vi": {
        "title": "Tổng hợp chấm công bất thường",
        "description": "Đi muộn, về sớm, thiếu chấm công theo bộ phận ra Excel",
        "prompt": "Đọc file xuất chấm công tôi chỉ định, tổng hợp những người đi muộn, về sớm, thiếu chấm công trong tháng này theo bộ phận thành một file Excel: mỗi người một dòng, ghi số lần và ngày; thêm một trang thống kê theo bộ phận, cuối cùng cho tôi biết ba bộ phận có nhiều bất thường nhất.",
        "needs": "File xuất chấm công"
      },
      "en": {
        "title": "Summarize attendance issues",
        "description": "Late, early leave and missed punches by department in Excel",
        "prompt": "Read the attendance export I point you to and summarize everyone who was late, left early or missed a punch this month into an Excel file by department: one row per person with counts and dates, plus a sheet of totals per department. Then tell me the three departments with the most issues.",
        "needs": "Attendance export"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 7
  },
  {
    "id": "hs_defect_pareto",
    "category": "factory",
    "kind": "prompt",
    "icon": "pie",
    "tone": "rose",
    "title": "做一张不良柏拉图",
    "description": "按不良类型统计占比，出带累计百分比的柏拉图",
    "prompt": "用我给的[上月]质检不良记录，按不良类型统计数量和占比，做成柏拉图（Excel，带累计百分比折线），并写三句话说明前三大不良的可能原因。",
    "needs": "质检不良记录",
    "i18n": {
      "vi": {
        "title": "Lập biểu đồ Pareto lỗi",
        "description": "Thống kê tỷ lệ theo loại lỗi, biểu đồ Pareto có phần trăm lũy kế",
        "prompt": "Dùng dữ liệu lỗi kiểm tra chất lượng [tháng trước] tôi gửi, thống kê số lượng và tỷ lệ theo loại lỗi, lập biểu đồ Pareto (Excel, có đường phần trăm lũy kế), và viết ba câu về nguyên nhân có thể của ba lỗi lớn nhất.",
        "needs": "Dữ liệu lỗi chất lượng"
      },
      "en": {
        "title": "Build a defect Pareto chart",
        "description": "Defect shares by type with a cumulative percentage line",
        "prompt": "Using [last month's] quality defect records I give you, count each defect type and its share, build a Pareto chart in Excel with a cumulative percentage line, and write three sentences on the likely causes of the top three defects.",
        "needs": "Defect records"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  },
  {
    "id": "hs_translate_roster",
    "category": "factory",
    "kind": "prompt",
    "icon": "globe",
    "tone": "teal",
    "title": "排班表翻译成越南语",
    "description": "保留表格格式，车间和岗位名用统一译名",
    "prompt": "把这份排班表翻译成[越南语]，保留原表格格式，车间和岗位名用厂内统一译名，另存一份。",
    "needs": "排班表",
    "i18n": {
      "vi": {
        "title": "Dịch bảng phân ca",
        "description": "Giữ định dạng bảng, tên xưởng và vị trí dùng bản dịch thống nhất",
        "prompt": "Dịch bảng phân ca này sang [tiếng Trung], giữ nguyên định dạng bảng, tên xưởng và vị trí dùng bản dịch thống nhất của nhà máy, lưu thành bản khác.",
        "needs": "Bảng phân ca"
      },
      "en": {
        "title": "Translate a shift roster",
        "description": "Keep the table format, use the plant's standard names",
        "prompt": "Translate this shift roster into [Vietnamese], keep the original table format, use the plant's standard names for workshops and posts, and save a copy.",
        "needs": "Shift roster"
      }
    },
    "quick": false,
    "is_new": false,
    "department_users": 0
  }
]

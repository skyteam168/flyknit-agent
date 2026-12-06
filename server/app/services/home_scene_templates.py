"""首页场景卡片的内置模板（docs/home-scenes.md）。

IT 在后台点「导入内置场景」时一次性复制成 home_scenes 里的普通条目，之后可以随便改、停用、删；
再次导入只补还没导入过的模板（按 template 字段认）。三语齐全，员工端按界面语言显示。

每条：id、分类、形态、图标、颜色、中文（标题 / 介绍 / 提示词 / 要准备什么）、越南语、英语。
提示词里的 [方括号] 是员工要换成自己内容的地方，员工端会标蓝。
"""

from __future__ import annotations

from typing import TypedDict


class _Text(TypedDict):
    title: str
    description: str
    prompt: str
    needs: str


class Template(TypedDict):
    id: str
    category: str
    kind: str
    icon: str
    tone: str
    zh: _Text
    vi: _Text
    en: _Text


def _t(title: str, description: str, prompt: str, needs: str) -> _Text:
    return {"title": title, "description": description, "prompt": prompt, "needs": needs}


TEMPLATES: list[Template] = [
    # ---------- 通用办公 ----------
    {
        "id": "weekly-report", "category": "office", "kind": "skill", "icon": "doc", "tone": "indigo",
        "zh": _t("写周报", "把这周做的事整理成周报，结论在前、用数字说话",
                 "帮我写本周周报：这周主要做了[列几件事]，遇到的问题[有就写]，下周计划[列几件事]。按「完成 / 问题 / 下周计划」三段写，结论放前面，控制在一页。",
                 "本周要点"),
        "vi": _t("Viết báo cáo tuần", "Sắp xếp việc trong tuần thành báo cáo, kết luận trước, nói bằng số liệu",
                 "Viết giúp tôi báo cáo tuần này: tuần này chủ yếu đã làm [liệt kê vài việc], vấn đề gặp phải [nếu có], kế hoạch tuần sau [liệt kê vài việc]. Chia ba phần «Đã xong / Vấn đề / Kế hoạch tuần sau», kết luận đặt trước, gói gọn trong một trang.",
                 "Điểm chính trong tuần"),
        "en": _t("Write a weekly report", "Turn this week's work into a report: conclusions first, backed by numbers",
                 "Write my weekly report: this week I mainly [list a few things], problems I ran into [if any], next week's plan [list a few things]. Use three sections, Done / Issues / Next week, put conclusions first and keep it to one page.",
                 "This week's highlights"),
    },
    {
        "id": "excel-insight", "category": "office", "kind": "skill", "icon": "chart", "tone": "teal",
        "zh": _t("分析表格并出图", "找出数据里的变化和异常，配好图表，结论写在最上面",
                 "分析这份表格：按[月份 / 车间]汇总，找出变化最大的三项和异常值，配一张合适的图表，结论写在最上面。",
                 "Excel 文件"),
        "vi": _t("Phân tích bảng và vẽ biểu đồ", "Tìm thay đổi và điểm bất thường trong dữ liệu, kèm biểu đồ, kết luận ở đầu",
                 "Phân tích bảng này: tổng hợp theo [tháng / xưởng], tìm ba mục thay đổi nhiều nhất và các giá trị bất thường, kèm một biểu đồ phù hợp, kết luận viết ở trên cùng.",
                 "File Excel"),
        "en": _t("Analyze a sheet and chart it", "Find the changes and outliers in the data, add a chart, conclusion on top",
                 "Analyze this spreadsheet: summarize by [month / workshop], find the three biggest changes and any outliers, add a suitable chart, and put the conclusion at the top.",
                 "Excel file"),
    },
    {
        "id": "outline-to-ppt", "category": "office", "kind": "skill", "icon": "slides", "tone": "indigo",
        "zh": _t("大纲变成 PPT", "给要点，出一份能直接讲的幻灯片",
                 "把这些要点做成[10]页左右的汇报 PPT：[粘贴要点]。风格简洁，每页一个结论，最后一页写下一步。",
                 "要点或文档"),
        "vi": _t("Biến dàn ý thành PPT", "Đưa ý chính, nhận bộ slide có thể trình bày ngay",
                 "Làm các ý chính này thành PPT báo cáo khoảng [10] trang: [dán ý chính]. Phong cách gọn gàng, mỗi trang một kết luận, trang cuối ghi bước tiếp theo.",
                 "Ý chính hoặc tài liệu"),
        "en": _t("Turn an outline into slides", "Give the key points, get a deck you can present",
                 "Turn these points into a report deck of about [10] slides: [paste the points]. Clean style, one conclusion per slide, and a final slide with next steps.",
                 "Points or a document"),
    },
    {
        "id": "meeting-minutes", "category": "office", "kind": "skill", "icon": "list", "tone": "amber",
        "zh": _t("会议记录整理成纪要", "分开列出要点、决议和待办（负责人 + 截止日期）",
                 "把我粘贴的会议记录整理成一份 Word 会议纪要：会议主题、参会人、讨论要点、决议事项、待办（负责人 + 截止日期）分开列，语气正式。[粘贴会议记录]",
                 "会议记录"),
        "vi": _t("Soạn biên bản cuộc họp", "Tách riêng nội dung chính, quyết định và việc cần làm (người phụ trách + hạn)",
                 "Sắp xếp ghi chép cuộc họp tôi dán vào thành biên bản Word: chủ đề, người tham dự, nội dung thảo luận, quyết định, việc cần làm (người phụ trách + hạn chót) tách riêng, văn phong trang trọng. [dán ghi chép cuộc họp]",
                 "Ghi chép cuộc họp"),
        "en": _t("Turn notes into minutes", "Separate key points, decisions and action items (owner + due date)",
                 "Turn the meeting notes I paste into formal Word meeting minutes: topic, attendees, discussion points, decisions, and action items (owner + due date) as separate sections. [paste the notes]",
                 "Meeting notes"),
    },
    {
        "id": "compare-quotes", "category": "office", "kind": "prompt", "icon": "search", "tone": "teal",
        "zh": _t("对比两份供应商报价", "逐项列出单价、交期、付款条件的差异，算出总价差",
                 "对比我给你的两份供应商报价单：按物料逐项列出单价、交期、付款条件的差异，算出总价差，标出哪一家在哪几项更划算，最后给一句选择建议和理由。",
                 "两份报价单"),
        "vi": _t("So sánh hai bảng báo giá", "Liệt kê chênh lệch đơn giá, thời gian giao, điều kiện thanh toán, tính chênh lệch tổng",
                 "So sánh hai bảng báo giá nhà cung cấp tôi gửi: liệt kê theo từng vật tư chênh lệch về đơn giá, thời gian giao hàng, điều kiện thanh toán, tính chênh lệch tổng giá, đánh dấu bên nào có lợi hơn ở mục nào, cuối cùng đưa ra một câu đề xuất kèm lý do.",
                 "Hai bảng báo giá"),
        "en": _t("Compare two supplier quotes", "List price, lead time and payment term differences, work out the total gap",
                 "Compare the two supplier quotations I give you: list the differences in unit price, lead time and payment terms item by item, work out the total price difference, mark which supplier is better on which items, and end with a one-line recommendation and the reason.",
                 "Two quotations"),
    },
    {
        "id": "tidy-downloads", "category": "office", "kind": "prompt", "icon": "folder", "tone": "amber",
        "zh": _t("整理下载文件夹", "先给整理方案，确认后再移动；重复文件只列出不删",
                 "帮我整理[下载]文件夹：先按文件类型和月份列出整理方案给我看，确认后再移动；重复的文件只列出来，不要删除。",
                 ""),
        "vi": _t("Sắp xếp thư mục Tải xuống", "Đưa phương án trước, xác nhận rồi mới di chuyển; tệp trùng chỉ liệt kê",
                 "Giúp tôi sắp xếp thư mục [Tải xuống]: trước tiên đưa ra phương án sắp xếp theo loại tệp và tháng để tôi xem, xác nhận rồi mới di chuyển; tệp trùng chỉ liệt kê, không xóa.",
                 ""),
        "en": _t("Tidy up the Downloads folder", "Plan first, move only after you confirm; duplicates are only listed",
                 "Tidy up my [Downloads] folder: first show me a plan that groups files by type and month, and only move them after I confirm. Just list duplicate files, do not delete them.",
                 ""),
    },
    {
        "id": "check-invoices", "category": "office", "kind": "prompt", "icon": "doc", "tone": "rose",
        "zh": _t("检查发票清单", "找出重复发票号、金额对不上、日期不在本月的行",
                 "检查这份发票明细表：找出发票号重复、金额与合计对不上、日期超出本月的行，标黄后另存一份，并列出有问题的行号和原因。",
                 "发票明细表"),
        "vi": _t("Kiểm tra danh sách hóa đơn", "Tìm dòng trùng số hóa đơn, lệch số tiền, ngày ngoài tháng này",
                 "Kiểm tra bảng chi tiết hóa đơn này: tìm các dòng trùng số hóa đơn, số tiền không khớp tổng, ngày ngoài tháng này, tô vàng rồi lưu thành bản khác, và liệt kê số dòng có vấn đề cùng lý do.",
                 "Bảng chi tiết hóa đơn"),
        "en": _t("Check an invoice list", "Find duplicate numbers, mismatched amounts and dates outside this month",
                 "Check this invoice list: find rows with duplicate invoice numbers, amounts that do not match the total, or dates outside this month; highlight them in yellow, save a copy, and list the problem rows with the reason.",
                 "Invoice list"),
    },
    # ---------- 文稿创作 ----------
    {
        "id": "rewrite-tone", "category": "write", "kind": "prompt", "icon": "pen", "tone": "indigo",
        "zh": _t("按公司口吻改写", "改成正式、能直接对外发的稿子，保留数据",
                 "用公司对外的正式口吻改写这段文字：[粘贴原稿]。保留所有数据，去掉口语，控制在[300]字以内。",
                 "原稿"),
        "vi": _t("Viết lại theo giọng công ty", "Chuyển thành bản trang trọng, gửi ra ngoài được, giữ nguyên số liệu",
                 "Viết lại đoạn này theo giọng văn trang trọng của công ty: [dán bản gốc]. Giữ nguyên mọi số liệu, bỏ văn nói, không quá [300] chữ.",
                 "Bản gốc"),
        "en": _t("Rewrite in the company voice", "Make it formal and ready to send out, keeping every figure",
                 "Rewrite this text in our formal company voice: [paste the draft]. Keep all figures, remove casual phrasing, and stay within [300] words.",
                 "Draft"),
    },
    {
        "id": "official-notice", "category": "write", "kind": "prompt", "icon": "doc", "tone": "teal",
        "zh": _t("写通知 / 公文", "给事由和时间，出规范格式的通知",
                 "写一份通知：事由[事由]，时间[日期]，范围[部门]，需要大家[做什么]。按公司公文格式，语气正式、简洁。",
                 "事由、时间"),
        "vi": _t("Viết thông báo / công văn", "Đưa lý do và thời gian, nhận thông báo đúng thể thức",
                 "Viết một thông báo: lý do [lý do], thời gian [ngày], phạm vi [bộ phận], mọi người cần [làm gì]. Theo thể thức công văn của công ty, trang trọng, ngắn gọn.",
                 "Lý do, thời gian"),
        "en": _t("Write a notice", "Give the reason and date, get a properly formatted notice",
                 "Write a notice: reason [reason], date [date], applies to [department], everyone needs to [what to do]. Use the company's official format, formal and concise.",
                 "Reason, date"),
    },
    {
        "id": "proofread", "category": "write", "kind": "prompt", "icon": "search", "tone": "amber",
        "zh": _t("润色和审校", "改错别字、病句，标出可能的敏感词",
                 "帮我审校这篇稿子：改错别字和病句，标出可能的敏感词和不准确的说法，最后列出改了哪些地方。[粘贴文稿]",
                 "文稿"),
        "vi": _t("Biên tập và soát lỗi", "Sửa lỗi chính tả, câu sai, đánh dấu từ nhạy cảm",
                 "Soát giúp tôi bài này: sửa lỗi chính tả và câu sai, đánh dấu từ có thể nhạy cảm và cách nói chưa chính xác, cuối cùng liệt kê những chỗ đã sửa. [dán bài viết]",
                 "Bài viết"),
        "en": _t("Proofread and polish", "Fix typos and awkward sentences, flag sensitive wording",
                 "Proofread this text: fix typos and awkward sentences, flag possibly sensitive or inaccurate wording, and list every change at the end. [paste the text]",
                 "Text"),
    },
    {
        "id": "sop-training", "category": "write", "kind": "skill", "icon": "slides", "tone": "rose",
        "zh": _t("SOP 做成培训 PPT", "每页一个步骤，最后放检验理解的小问题",
                 "把这份作业指导书（SOP）做成[10]页以内的新员工培训 PPT：每页一个步骤，写清楚要点和注意事项，最后一页放 5 道检验理解的小问题。",
                 "SOP 文件"),
        "vi": _t("Biến SOP thành PPT đào tạo", "Mỗi trang một bước, cuối cùng có câu hỏi kiểm tra",
                 "Biến tài liệu hướng dẫn công việc (SOP) này thành PPT đào tạo nhân viên mới không quá [10] trang: mỗi trang một bước, ghi rõ điểm chính và lưu ý, trang cuối có 5 câu hỏi kiểm tra mức độ hiểu.",
                 "File SOP"),
        "en": _t("Turn an SOP into training slides", "One step per slide, with check questions at the end",
                 "Turn this work instruction (SOP) into a new-hire training deck of at most [10] slides: one step per slide with key points and cautions, and a final slide with 5 questions to check understanding.",
                 "SOP file"),
    },
    # ---------- 设计 ----------
    {
        "id": "event-poster", "category": "design", "kind": "skill", "icon": "image", "tone": "rose",
        "zh": _t("活动海报", "给主题和文案，出一张能直接用的海报",
                 "生成图片：做一张[活动名]海报，主题[一句话]，主色用[品牌色]，放上活动时间和地点[时间地点]，尺寸[1080×1920]。",
                 "主题、文案"),
        "vi": _t("Poster sự kiện", "Đưa chủ đề và nội dung, nhận poster dùng được ngay",
                 "Tạo ảnh: làm poster [tên sự kiện], chủ đề [một câu], màu chính [màu thương hiệu], ghi thời gian và địa điểm [thời gian, địa điểm], kích thước [1080×1920].",
                 "Chủ đề, nội dung"),
        "en": _t("Event poster", "Give a theme and copy, get a ready-to-use poster",
                 "Generate an image: an [event name] poster, theme [one line], main colour [brand colour], with the date and venue [date, venue], size [1080×1920].",
                 "Theme, copy"),
    },
    {
        "id": "multi-size", "category": "design", "kind": "skill", "icon": "layers", "tone": "indigo",
        "zh": _t("一稿多尺寸", "一张图裁成各平台要的尺寸，主体不被裁掉",
                 "把这张图改成[朋友圈 / 抖音 / 淘宝主图]几个尺寸，主体不要被裁掉，分别保存。",
                 "原图"),
        "vi": _t("Một ảnh nhiều kích thước", "Cắt một ảnh theo kích thước từng nền tảng, không mất chủ thể",
                 "Đổi ảnh này thành các kích thước [Zalo / TikTok / ảnh chính sàn TMĐT], không cắt mất chủ thể, lưu riêng từng bản.",
                 "Ảnh gốc"),
        "en": _t("One design, many sizes", "Resize one image for each platform without cropping the subject",
                 "Resize this image for [Instagram / TikTok / marketplace main image], keep the subject uncropped, and save each version separately.",
                 "Original image"),
    },
    {
        "id": "swap-background", "category": "design", "kind": "skill", "icon": "image", "tone": "teal",
        "zh": _t("改图换背景", "去背景、换场景，保留产品细节",
                 "把这张产品图换成[纯白 / 户外场景]背景，光线自然，保留产品细节。",
                 "图片"),
        "vi": _t("Đổi nền ảnh", "Xóa nền, đổi bối cảnh, giữ chi tiết sản phẩm",
                 "Đổi nền ảnh sản phẩm này thành [trắng trơn / ngoài trời], ánh sáng tự nhiên, giữ chi tiết sản phẩm.",
                 "Ảnh"),
        "en": _t("Change the background", "Remove or replace the background, keep product detail",
                 "Change the background of this product photo to [plain white / outdoor scene], with natural lighting and the product detail kept.",
                 "Image"),
    },
    # ---------- 电商 ----------
    {
        "id": "listing-title", "category": "shop", "kind": "prompt", "icon": "cart", "tone": "amber",
        "zh": _t("商品标题和卖点", "按平台规则写标题和五条卖点",
                 "为这款产品写[淘宝 / 亚马逊]标题和 5 条卖点：[粘贴产品参数]。突出[核心卖点]，符合平台规则，带上常用搜索词。",
                 "产品参数"),
        "vi": _t("Tiêu đề và điểm bán hàng", "Viết tiêu đề và năm điểm nổi bật theo quy tắc sàn",
                 "Viết tiêu đề [Shopee / Amazon] và 5 điểm bán hàng cho sản phẩm này: [dán thông số]. Nhấn mạnh [điểm mạnh chính], đúng quy tắc sàn, có từ khóa tìm kiếm phổ biến.",
                 "Thông số sản phẩm"),
        "en": _t("Listing title and bullets", "Write a title and five bullet points to the platform's rules",
                 "Write an [Amazon / Shopee] title and 5 bullet points for this product: [paste the specs]. Highlight [key selling point], follow the platform rules and include common search terms.",
                 "Product specs"),
    },
    {
        "id": "detail-page", "category": "shop", "kind": "prompt", "icon": "doc", "tone": "indigo",
        "zh": _t("详情页文案", "从参数到详情页结构和每屏文案",
                 "按详情页结构写文案：首屏痛点、三屏核心卖点、参数表、售后说明。产品是[产品名]，参数[粘贴参数]。",
                 "产品资料"),
        "vi": _t("Nội dung trang chi tiết", "Từ thông số đến bố cục và nội dung từng màn hình",
                 "Viết nội dung trang chi tiết theo bố cục: màn đầu nêu vấn đề, ba màn điểm bán hàng chính, bảng thông số, chính sách hậu mãi. Sản phẩm là [tên sản phẩm], thông số [dán thông số].",
                 "Tài liệu sản phẩm"),
        "en": _t("Product detail page copy", "From specs to page structure and copy for each section",
                 "Write product detail page copy: an opening pain point, three key-benefit sections, a spec table and after-sales terms. The product is [product name], specs [paste the specs].",
                 "Product info"),
    },
    {
        "id": "review-analysis", "category": "shop", "kind": "skill", "icon": "chart", "tone": "rose",
        "zh": _t("评论分析", "差评归类、统计占比，找出最该先改的问题",
                 "分析这份评论导出：按问题归类差评，统计各类占比，给出最该先改的三件事和改法。",
                 "评论导出表"),
        "vi": _t("Phân tích đánh giá", "Phân loại đánh giá xấu, thống kê tỷ lệ, tìm vấn đề cần sửa trước",
                 "Phân tích file xuất đánh giá này: phân loại đánh giá xấu theo vấn đề, thống kê tỷ lệ từng loại, đưa ra ba việc cần sửa trước và cách sửa.",
                 "File xuất đánh giá"),
        "en": _t("Review analysis", "Group negative reviews, count shares, find what to fix first",
                 "Analyze this review export: group the negative reviews by problem, show each group's share, and give the three things to fix first and how.",
                 "Review export"),
    },
    # ---------- 外贸 ----------
    {
        "id": "cold-email", "category": "trade", "kind": "prompt", "icon": "mail", "tone": "indigo",
        "zh": _t("多语开发信", "按客户国家和行业写开发信",
                 "给[国家]的[行业]客户写一封英文开发信，介绍我们的[产品]和优势[优势]，150 词以内，语气专业，再附一版[越南语]。",
                 "客户信息"),
        "vi": _t("Thư chào hàng đa ngôn ngữ", "Viết thư chào hàng theo quốc gia và ngành của khách",
                 "Viết thư chào hàng tiếng Anh cho khách hàng ngành [ngành] ở [quốc gia], giới thiệu [sản phẩm] và ưu điểm [ưu điểm], dưới 150 từ, giọng chuyên nghiệp, kèm một bản [tiếng Trung].",
                 "Thông tin khách hàng"),
        "en": _t("Multilingual cold email", "Write an outreach email by customer country and industry",
                 "Write an English cold email to a [industry] customer in [country], introducing our [product] and strengths [strengths], under 150 words, professional, plus a [Vietnamese] version.",
                 "Customer info"),
    },
    {
        "id": "inquiry-reply", "category": "trade", "kind": "prompt", "icon": "globe", "tone": "teal",
        "zh": _t("询盘分析和回复", "判断询盘值不值得跟，起草回复",
                 "分析这封询盘：[粘贴询盘]。判断是否值得跟进和理由，起草一封回复，问清数量、交期和付款方式。",
                 "询盘邮件"),
        "vi": _t("Phân tích và trả lời yêu cầu báo giá", "Đánh giá yêu cầu có đáng theo không, soạn thư trả lời",
                 "Phân tích yêu cầu báo giá này: [dán nội dung]. Đánh giá có đáng theo không và vì sao, soạn thư trả lời hỏi rõ số lượng, thời gian giao và phương thức thanh toán.",
                 "Email yêu cầu"),
        "en": _t("Analyze and answer an inquiry", "Judge whether it's worth pursuing and draft a reply",
                 "Analyze this inquiry: [paste the inquiry]. Say whether it is worth pursuing and why, then draft a reply asking for quantity, lead time and payment terms.",
                 "Inquiry email"),
    },
    {
        "id": "proforma", "category": "trade", "kind": "prompt", "icon": "doc", "tone": "amber",
        "zh": _t("报价单 / PI", "生成报价单和形式发票（Excel）",
                 "生成一份形式发票 PI（Excel）：客户[名称]，品名[品名]，数量[数量]，单价[单价]，[FOB 港口]，付款方式[30% 预付]，自动算合计。",
                 "品名、数量、价格"),
        "vi": _t("Báo giá / PI", "Tạo báo giá và hóa đơn chiếu lệ (Excel)",
                 "Tạo hóa đơn chiếu lệ PI (Excel): khách hàng [tên], hàng hóa [tên hàng], số lượng [số lượng], đơn giá [đơn giá], [FOB cảng], thanh toán [trả trước 30%], tự tính tổng.",
                 "Tên hàng, số lượng, giá"),
        "en": _t("Quotation / PI", "Generate a quotation and proforma invoice (Excel)",
                 "Create a proforma invoice (Excel): customer [name], item [item], quantity [qty], unit price [price], [FOB port], payment [30% deposit], with totals calculated.",
                 "Item, quantity, price"),
    },
    # ---------- 生产 ----------
    {
        "id": "attendance", "category": "factory", "kind": "prompt", "icon": "cal", "tone": "indigo",
        "zh": _t("汇总本月考勤异常", "迟到、早退、缺卡按部门汇总成 Excel",
                 "读取我指定的考勤导出表，把本月迟到、早退、缺卡的人按部门汇总成一张 Excel：每人一行，列出次数和日期；再单独一页按部门统计，最后告诉我异常最多的三个部门。",
                 "考勤导出表"),
        "vi": _t("Tổng hợp chấm công bất thường", "Đi muộn, về sớm, thiếu chấm công theo bộ phận ra Excel",
                 "Đọc file xuất chấm công tôi chỉ định, tổng hợp những người đi muộn, về sớm, thiếu chấm công trong tháng này theo bộ phận thành một file Excel: mỗi người một dòng, ghi số lần và ngày; thêm một trang thống kê theo bộ phận, cuối cùng cho tôi biết ba bộ phận có nhiều bất thường nhất.",
                 "File xuất chấm công"),
        "en": _t("Summarize attendance issues", "Late, early leave and missed punches by department in Excel",
                 "Read the attendance export I point you to and summarize everyone who was late, left early or missed a punch this month into an Excel file by department: one row per person with counts and dates, plus a sheet of totals per department. Then tell me the three departments with the most issues.",
                 "Attendance export"),
    },
    {
        "id": "defect-pareto", "category": "factory", "kind": "prompt", "icon": "pie", "tone": "rose",
        "zh": _t("做一张不良柏拉图", "按不良类型统计占比，出带累计百分比的柏拉图",
                 "用我给的[上月]质检不良记录，按不良类型统计数量和占比，做成柏拉图（Excel，带累计百分比折线），并写三句话说明前三大不良的可能原因。",
                 "质检不良记录"),
        "vi": _t("Lập biểu đồ Pareto lỗi", "Thống kê tỷ lệ theo loại lỗi, biểu đồ Pareto có phần trăm lũy kế",
                 "Dùng dữ liệu lỗi kiểm tra chất lượng [tháng trước] tôi gửi, thống kê số lượng và tỷ lệ theo loại lỗi, lập biểu đồ Pareto (Excel, có đường phần trăm lũy kế), và viết ba câu về nguyên nhân có thể của ba lỗi lớn nhất.",
                 "Dữ liệu lỗi chất lượng"),
        "en": _t("Build a defect Pareto chart", "Defect shares by type with a cumulative percentage line",
                 "Using [last month's] quality defect records I give you, count each defect type and its share, build a Pareto chart in Excel with a cumulative percentage line, and write three sentences on the likely causes of the top three defects.",
                 "Defect records"),
    },
    {
        "id": "inspection-sheet", "category": "factory", "kind": "prompt", "icon": "list", "tone": "amber",
        "zh": _t("生成每日巡检表", "设备巡检记录表，打印正好一页 A4",
                 "帮我做一张[设备]每日巡检记录表（Excel）：设备名称、巡检项目、标准、早中晚三次结果、异常说明、巡检人签名，打印时正好一页 A4 横向。",
                 ""),
        "vi": _t("Tạo bảng kiểm tra hằng ngày", "Bảng ghi kiểm tra thiết bị, in vừa một trang A4",
                 "Giúp tôi tạo bảng ghi kiểm tra [thiết bị] hằng ngày (Excel): tên thiết bị, hạng mục kiểm tra, tiêu chuẩn, kết quả ba lần sáng/trưa/tối, mô tả bất thường, chữ ký người kiểm tra; in vừa một trang A4 ngang.",
                 ""),
        "en": _t("Create a daily inspection sheet", "An equipment check sheet that prints on one A4 page",
                 "Create a daily [equipment] inspection sheet in Excel: equipment name, check item, standard, results for morning/noon/evening, abnormality notes and inspector signature, fitting on one landscape A4 page when printed.",
                 ""),
    },
    {
        "id": "translate-roster", "category": "factory", "kind": "prompt", "icon": "globe", "tone": "teal",
        "zh": _t("排班表翻译成越南语", "保留表格格式，车间和岗位名用统一译名",
                 "把这份排班表翻译成[越南语]，保留原表格格式，车间和岗位名用厂内统一译名，另存一份。",
                 "排班表"),
        "vi": _t("Dịch bảng phân ca", "Giữ định dạng bảng, tên xưởng và vị trí dùng bản dịch thống nhất",
                 "Dịch bảng phân ca này sang [tiếng Trung], giữ nguyên định dạng bảng, tên xưởng và vị trí dùng bản dịch thống nhất của nhà máy, lưu thành bản khác.",
                 "Bảng phân ca"),
        "en": _t("Translate a shift roster", "Keep the table format, use the plant's standard names",
                 "Translate this shift roster into [Vietnamese], keep the original table format, use the plant's standard names for workshops and posts, and save a copy.",
                 "Shift roster"),
    },
]

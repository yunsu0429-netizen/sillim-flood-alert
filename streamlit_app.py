"""Streamlit Community Cloud 진입점: 왼쪽 메뉴의 페이지 이름과 순서를 정한다."""
import streamlit as st

pg = st.navigation([
    st.Page("app_sillim.py", title="신림동 반지하 일대 침수위험", default=True),
    st.Page("pages/2_서울_전역_현재_침수위험.py", title="서울 전역 현재 침수위험", url_path="서울_전역_현재_침수위험"),
])
pg.run()
